// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Microsoft.VisualStudio.Composition
{
    using System;
    using System.Collections.Generic;
    using System.Collections.Immutable;
    using System.Diagnostics;
    using System.Diagnostics.CodeAnalysis;
    using System.Globalization;
    using System.Linq;
    using System.Runtime.CompilerServices;
    using System.Xml.Linq;
    using Microsoft.VisualStudio.Composition.Reflection;
    using Microsoft.VisualStudio.Threading;
    using IAsyncDisposable = System.IAsyncDisposable;

    public class CompositionConfiguration
    {
        private static readonly ImmutableHashSet<ComposablePartDefinition> AlwaysBundledParts = ImmutableHashSet.Create(
            ExportProvider.ExportProviderPartDefinition,
            PassthroughMetadataViewProvider.PartDefinition,
            MetadataViewDirectProvider.PartDefinition,
            MetadataViewClassProvider.PartDefinition,
            MetadataViewClassDefaultCtorProvider.PartDefinition,
            ExportMetadataViewInterfaceEmitProxy.PartDefinition)
            .Add(MetadataViewImplProxy.PartDefinition);

        private ImmutableDictionary<ComposablePartDefinition, string> effectiveSharingBoundaryOverrides;

        private CompositionConfiguration(ComposableCatalog catalog, ISet<ComposedPart> parts, IReadOnlyDictionary<Type, ExportDefinitionBinding> metadataViewsAndProviders, IImmutableStack<IReadOnlyCollection<ComposedPartDiagnostic>> compositionErrors, ImmutableDictionary<ComposablePartDefinition, string> effectiveSharingBoundaryOverrides)
        {
            Requires.NotNull(catalog, nameof(catalog));
            Requires.NotNull(parts, nameof(parts));
            Requires.NotNull(metadataViewsAndProviders, nameof(metadataViewsAndProviders));
            Requires.NotNull(compositionErrors, nameof(compositionErrors));
            Requires.NotNull(effectiveSharingBoundaryOverrides, nameof(effectiveSharingBoundaryOverrides));

            this.Catalog = catalog;
            this.Parts = parts;
            this.MetadataViewsAndProviders = metadataViewsAndProviders;
            this.CompositionErrors = compositionErrors;
            this.effectiveSharingBoundaryOverrides = effectiveSharingBoundaryOverrides;
        }

        /// <summary>
        /// Gets the catalog that backs this configuration.
        /// This may be a smaller catalog than the one passed in to create this configuration
        /// if invalid parts were removed.
        /// </summary>
        public ComposableCatalog Catalog { get; private set; }

        /// <summary>
        /// Gets the composed parts, with exports satisfied, that make up this configuration.
        /// </summary>
        public ISet<ComposedPart> Parts { get; private set; }

        /// <summary>
        /// Gets a map of metadata views and their matching providers.
        /// </summary>
        public IReadOnlyDictionary<Type, ExportDefinitionBinding> MetadataViewsAndProviders { get; private set; }

        /// <summary>
        /// Gets the compositional errors detected while creating this configuration that led to the removal
        /// of parts from the catalog backing this configuration.
        /// </summary>
        /// <remarks>
        /// The errors are collected as a stack. The topmost stack element represents the first level of errors detected.
        /// As errors are detected and parts removed to achieve a 'stable composition', each cycle of removing parts
        /// and detecting additional errors gets a deeper element in the stack.
        /// Therefore the 'root cause' of all failures is generally found in the topmost stack element.
        /// </remarks>
        public IImmutableStack<IReadOnlyCollection<ComposedPartDiagnostic>> CompositionErrors { get; private set; }

        internal Resolver Resolver => this.Catalog.Resolver;

        public static CompositionConfiguration Create(ComposableCatalog catalog)
        {
            Requires.NotNull(catalog, nameof(catalog));

            // We consider all the parts in the catalog, plus the specially synthesized ones
            // that should always be applied.
            var customizedCatalog = catalog.AddParts(AlwaysBundledParts);

            // Construct our part builders, initialized with all their imports satisfied.
            // We explicitly use reference equality because ComposablePartDefinition.Equals is too slow, and unnecessary for this.
            var partDefinitions = customizedCatalog.Parts.ToArray();
            var satisfyingImportsByPart = new ImmutableDictionary<ImportDefinitionBinding, IReadOnlyList<ExportDefinitionBinding>>[partDefinitions.Length];
            System.Threading.Tasks.Parallel.For(0, partDefinitions.Length, i =>
                satisfyingImportsByPart[i] = partDefinitions[i].Imports.ToImmutableDictionary(imp => imp, imp => customizedCatalog.GetExports(imp.ImportDefinition)));
            var partBuilders = new Dictionary<ComposablePartDefinition, PartBuilder>(ReferenceEquality<ComposablePartDefinition>.Default);
            for (int i = 0; i < partDefinitions.Length; i++)
            {
                partBuilders.Add(partDefinitions[i], new PartBuilder(partDefinitions[i], satisfyingImportsByPart[i]));
            }

            // Create a lookup table that gets all immediate importers for each part.
            foreach (PartBuilder partBuilder in partBuilders.Values)
            {
                // We want to understand who imports each part so we can properly propagate sharing boundaries
                // for MEFv1 attributed parts. ExportFactory's that create sharing boundaries are an exception
                // because if a part has a factory that creates new sharing boundaries, the requirement for
                // that sharing boundary of the child scope shouldn't be interpreted as a requirement for that
                // same boundary by the parent part.
                // However, if the ExportFactory does not create sharing boundaries, it does in fact need all
                // the same sharing boundaries as the parts it constructs.
                var importedPartsExcludingFactoriesWithSharingBoundaries =
                    (from entry in partBuilder.SatisfyingExports
                     where !entry.Key.IsExportFactory || entry.Key.ImportDefinition.ExportFactorySharingBoundaries.Count == 0
                     from export in entry.Value
                     select export.PartDefinition).Distinct(ReferenceEquality<ComposablePartDefinition>.Default);
                foreach (var importedPartDefinition in importedPartsExcludingFactoriesWithSharingBoundaries)
                {
                    var importedPartBuilder = partBuilders[importedPartDefinition];
                    importedPartBuilder.ReportImportingPart(partBuilder);
                }
            }

            // Propagate sharing boundaries defined on parts to all importers (transitive closure).
            foreach (PartBuilder partBuilder in partBuilders.Values)
            {
                partBuilder.ApplySharingBoundary();
            }

            var sharingBoundaryOverrides = ComputeInferredSharingBoundaries(partBuilders.Values);

            // Build up our set of composed parts.
            var partsBuilder = ImmutableHashSet.CreateBuilder<ComposedPart>();
            foreach (var partBuilder in partBuilders.Values)
            {
                var composedPart = new ComposedPart(partBuilder.PartDefinition, partBuilder.SatisfyingExports, partBuilder.RequiredSharingBoundaries.ToImmutableHashSet());
                partsBuilder.Add(composedPart);
            }

            var parts = partsBuilder.ToImmutable();

            // Determine which metadata views to use for each applicable import.
            var metadataViewsAndProviders = GetMetadataViewProvidersMap(customizedCatalog);

            // Validate configuration.
            // PERF: Validation of each part and loop detection are independent, read-only analyses of the composed graph,
            // so run them concurrently. Errors are still collected in the same (deterministic) order as a serial run.
            var partsArray = parts.ToArray();
            var validationResults = new List<ComposedPartDiagnostic>[partsArray.Length];
            List<ComposedPartDiagnostic>? loopErrors = null;
            System.Threading.Tasks.Parallel.Invoke(
                () => loopErrors = FindLoops(parts).ToList(),
                () => System.Threading.Tasks.Parallel.For(0, partsArray.Length, i => validationResults[i] = partsArray[i].Validate(metadataViewsAndProviders).ToList()));

            var errors = new List<ComposedPartDiagnostic>();
            foreach (var result in validationResults)
            {
                errors.AddRange(result);
            }

            // Detect loops of all non-shared parts.
            errors.AddRange(loopErrors!);

            var initiallyViableParts = parts.Except(errors.SelectMany(error => error.Parts));
            errors.AddRange(FindPartsInUncreatableSharingBoundaries(initiallyViableParts, sharingBoundaryOverrides));

            // If errors are found, re-validate the salvaged parts in case there are parts whose dependencies are affected by the initial errors
            if (errors.Count > 0)
            {
                // Set salvaged parts to current catalog in case there are no errors
                var salvagedParts = parts;
                var salvagedPartDefinitions = catalog.Parts;

                List<ComposedPartDiagnostic> previousErrors = errors;
                Stack<IReadOnlyCollection<ComposedPartDiagnostic>> stackedErrors = new Stack<IReadOnlyCollection<ComposedPartDiagnostic>>();

                // While we still find errors we validate the exports so that we remove all dependency failures
                while (previousErrors.Count > 0)
                {
                    stackedErrors.Push(previousErrors);

                    // Get the salvaged parts
                    var invalidParts = previousErrors.SelectMany(error => error.Parts).ToList();

                    if (invalidParts.Count == 0)
                    {
                        // If we can't identify the faulty parts but we still have errors, we have to just throw.
                        throw new CompositionFailedException(Strings.FailStableComposition, ImmutableStack.Create<IReadOnlyCollection<ComposedPartDiagnostic>>(errors));
                    }

                    salvagedParts = salvagedParts.Except(invalidParts);
                    var invalidPartDefinitionsSet = new HashSet<ComposablePartDefinition>(invalidParts.Select(p => p.Definition));
                    salvagedPartDefinitions = salvagedPartDefinitions.Except(invalidPartDefinitionsSet);

                    // Empty the list so that we create a new one only with the new set of errors
                    previousErrors = new List<ComposedPartDiagnostic>();

                    foreach (var part in salvagedParts)
                    {
                        previousErrors.AddRange(part.RemoveSatisfyingExports(invalidPartDefinitionsSet));
                    }

                    var viableParts = salvagedParts.Except(previousErrors.SelectMany(error => error.Parts));
                    previousErrors.AddRange(FindPartsInUncreatableSharingBoundaries(viableParts, sharingBoundaryOverrides));
                }

                var finalCatalog = ComposableCatalog.Create(catalog.Resolver).AddParts(salvagedPartDefinitions);

                // We want the first found errors to come out of the stack first, so we need to invert the current stack.
                var compositionErrors = ImmutableStack.CreateRange(stackedErrors);

                var configuration = new CompositionConfiguration(
                    finalCatalog,
                    salvagedParts,
                    metadataViewsAndProviders,
                    compositionErrors,
                    sharingBoundaryOverrides);

                return configuration;
            }

            return new CompositionConfiguration(
                catalog,
                parts,
                metadataViewsAndProviders,
                ImmutableStack<IReadOnlyCollection<ComposedPartDiagnostic>>.Empty,
                sharingBoundaryOverrides);
        }

        private static ImmutableDictionary<Type, ExportDefinitionBinding> GetMetadataViewProvidersMap(ComposableCatalog customizedCatalog)
        {
            Requires.NotNull(customizedCatalog, nameof(customizedCatalog));

            var providers = (
                from part in customizedCatalog.Parts
                from export in part.ExportDefinitions
                where export.Value.ContractName == ContractNameServices.GetTypeIdentity(typeof(IMetadataViewProvider))
                orderby ExportProvider.GetOrderMetadata(export.Value.Metadata) descending
                let exportDefinitionBinding = new ExportDefinitionBinding(export.Value, part, default(MemberRef))
                let provider = (IMetadataViewProvider)part.ImportingConstructorOrFactory!.Instantiate(Type.EmptyTypes)
                select Tuple.Create(provider, exportDefinitionBinding)).ToList();

            var metadataTypes = new HashSet<Type>(
                from part in customizedCatalog.Parts
                from import in part.Imports
                where import.MetadataType != null
                select import.MetadataType);

            // Make sure that a couple of "primitive" metadata types are included.
            metadataTypes.Add(typeof(IDictionary<string, object>));
            metadataTypes.Add(typeof(IReadOnlyDictionary<string, object>));

            // Find metadata view providers for each metadata type.
            // Don't worry about the ones we can't find. Part validation happens later
            // and they will notice when metadata view providers aren't available and create errors at that time.
            var metadataViewsAndProviders = ImmutableDictionary.CreateBuilder<Type, ExportDefinitionBinding>();
            foreach (var metadataType in metadataTypes)
            {
                var provider = providers.FirstOrDefault(p => p.Item1.IsMetadataViewSupported(metadataType));
                if (provider != null)
                {
                    metadataViewsAndProviders.Add(metadataType, provider.Item2);
                }
            }

            return metadataViewsAndProviders.ToImmutable();
        }

        /// <inheritdoc cref="CreateExportProviderFactory(JoinableTaskFactory?)"/>
        public IExportProviderFactory CreateExportProviderFactory()
            => this.CreateExportProviderFactory(ExportProviderFactoryOptions.None, joinableTaskFactory: null);

        /// <summary>
        /// Creates an export provider factory with runtime behavior configured by the specified options.
        /// </summary>
        /// <param name="options">Options that control export provider runtime behavior.</param>
        /// <returns>The export provider factory.</returns>
        public IExportProviderFactory CreateExportProviderFactory(ExportProviderFactoryOptions options)
            => this.CreateExportProviderFactory(options, joinableTaskFactory: null);

        /// <summary>
        /// Creates an <see cref="IExportProviderFactory"/> for this composition configuration.
        /// </summary>
        /// <param name="joinableTaskFactory">The joinable task factory to use when synchronously disposing parts that implement <see cref="IAsyncDisposable"/>. May be <see langword="null"/>.</param>
        /// <returns>A factory that creates export providers for this composition.</returns>
        public IExportProviderFactory CreateExportProviderFactory(JoinableTaskFactory? joinableTaskFactory)
            => this.CreateExportProviderFactory(ExportProviderFactoryOptions.None, joinableTaskFactory);

        /// <summary>
        /// Creates an <see cref="IExportProviderFactory"/> for this composition configuration.
        /// </summary>
        /// <param name="options">Options that control export provider runtime behavior.</param>
        /// <param name="joinableTaskFactory">The joinable task factory to use when synchronously disposing parts that implement <see cref="IAsyncDisposable"/>. May be <see langword="null"/>.</param>
        /// <returns>A factory that creates export providers for this composition.</returns>
        public IExportProviderFactory CreateExportProviderFactory(ExportProviderFactoryOptions options, JoinableTaskFactory? joinableTaskFactory)
        {
            var composition = RuntimeComposition.CreateRuntimeComposition(this);
            return composition.CreateExportProviderFactory(options, joinableTaskFactory);
        }

        public string? GetEffectiveSharingBoundary(ComposablePartDefinition partDefinition)
        {
            Requires.NotNull(partDefinition, nameof(partDefinition));
            Requires.Argument(partDefinition.IsShared, "partDefinition", Strings.PartIsNotShared);

            this.effectiveSharingBoundaryOverrides.TryGetValue(partDefinition, out string? value);
            return value ?? partDefinition.SharingBoundary;
        }

        /// <summary>
        /// Returns the configuration if it is valid, otherwise throws an exception describing any compositional failures.
        /// </summary>
        /// <returns>This configuration.</returns>
        /// <exception cref="CompositionFailedException">Thrown if <see cref="CompositionErrors"/> is non-empty.</exception>
        /// <remarks>
        /// This method returns <c>this</c> so that it may be used in a 'fluent API' expression.
        /// </remarks>
        public CompositionConfiguration ThrowOnErrors()
        {
            this.Catalog.DiscoveredParts.ThrowOnErrors();

            if (this.CompositionErrors.IsEmpty)
            {
                return this;
            }

            throw new CompositionFailedException(Strings.ErrorsInComposition, this.CompositionErrors);
        }

        /// <summary>
        /// Detects whether a path exists between two nodes.
        /// </summary>
        /// <typeparam name="T">The type of node.</typeparam>
        /// <param name="origin">The node to start the search from.</param>
        /// <param name="target">The node to try to find a path to.</param>
        /// <param name="getDirectLinks">A function that enumerates the allowable steps to take from a given node.</param>
        /// <param name="visited">A reusable collection to use as part of the algorithm to avoid allocations for each call.</param>
        /// <returns>
        /// If a path is found, a non-empty stack describing the path including <paramref name="target"/> (as the deepest element)
        /// and excluding <paramref name="origin"/>.
        /// If a path is not found, an empty stack is returned.
        /// </returns>
        private static ImmutableStack<T> PathExistsBetween<T>(T origin, T target, Func<T, IEnumerable<T>> getDirectLinks, HashSet<T> visited)
            where T : notnull
        {
            Requires.NotNullAllowStructs(origin, nameof(origin));
            Requires.NotNullAllowStructs(target, nameof(target));
            Requires.NotNull(getDirectLinks, nameof(getDirectLinks));
            Requires.NotNull(visited, nameof(visited));

            if (visited.Add(origin))
            {
                foreach (var directLink in getDirectLinks(origin))
                {
                    if (directLink.Equals(target))
                    {
                        return ImmutableStack.Create(target);
                    }
                    else
                    {
                        var stack = PathExistsBetween(directLink, target, getDirectLinks, visited);
                        if (!stack.IsEmpty)
                        {
                            return stack.Push(directLink);
                        }
                    }
                }
            }

            return ImmutableStack<T>.Empty;
        }

        private static IEnumerable<ComposedPartDiagnostic> FindLoops(IEnumerable<ComposedPart> parts)
        {
            Requires.NotNull(parts, nameof(parts));

            var partByPartDefinition = parts.ToDictionary(p => p.Definition);
            var partByPartType = parts.ToDictionary(p => p.Definition.TypeRef);
            var partsAndDirectImports = new Dictionary<ComposedPart, IReadOnlyList<KeyValuePair<ImportDefinitionBinding, ComposedPart>>>();

            foreach (var part in parts)
            {
                var directlyImportedParts = (from importAndExports in part.SatisfyingExports
                                             from export in importAndExports.Value
                                             let exportingPart = partByPartDefinition[export.PartDefinition]
                                             select new KeyValuePair<ImportDefinitionBinding, ComposedPart>(importAndExports.Key, exportingPart)).ToList();
                partsAndDirectImports.Add(part, directlyImportedParts);
            }

            Func<Func<KeyValuePair<ImportDefinitionBinding, ComposedPart>, bool>, Func<ComposedPart, IEnumerable<ComposedPart>>> getDirectLinksWithFilter =
                filter => (part => partsAndDirectImports[part].Where(filter).Select(ip => ip.Value));
            var visited = new HashSet<ComposedPart>();

            // PERF: A path from a part back to itself exists only if the part sits in a non-trivial strongly connected component
            // (or has a self edge), and a path from B to A where A->B is an edge exists only if A and B share a component.
            // Computing components once lets us skip the O(V*E) depth-first searches for the vast majority of parts that
            // cannot be on a loop, while still producing exactly the same diagnostics (and paths) for those that are.
            Func<KeyValuePair<ImportDefinitionBinding, ComposedPart>, bool> nonSharedFilter = ip => !ip.Key.IsExportFactory && (!ip.Value.Definition.IsShared || PartCreationPolicyConstraint.IsNonSharedInstanceRequired(ip.Key.ImportDefinition));
            StronglyConnectedComponents nonSharedComponents = StronglyConnectedComponents.Compute(partsAndDirectImports, nonSharedFilter);

            // Find any loops of exclusively non-shared parts.
            var nonSharedPartsInLoops = new HashSet<ComposedPart>();
            foreach (var part in partsAndDirectImports.Keys)
            {
                if (nonSharedPartsInLoops.Contains(part))
                {
                    // Don't check and report parts already detected to be involved in a loop.
                    continue;
                }

                if (!nonSharedComponents.MayBeOnCycle(part))
                {
                    continue;
                }

                visited.Clear();
                var path = PathExistsBetween(part, part, getDirectLinksWithFilter(nonSharedFilter), visited);
                if (!path.IsEmpty)
                {
                    path = path.Push(part);
                    nonSharedPartsInLoops.UnionWith(path);
                    yield return new ComposedPartDiagnostic(path, Strings.LoopBetweenNonSharedParts);
                }
            }

            // Find loops even with shared parts where an importing constructor is involved.
            Func<KeyValuePair<ImportDefinitionBinding, ComposedPart>, bool> importingConstructorFilter = ip => !ip.Key.IsExportFactory && !ip.Key.IsLazy;
            StronglyConnectedComponents importingConstructorComponents = StronglyConnectedComponents.Compute(partsAndDirectImports, importingConstructorFilter);
            foreach (var partAndImports in partsAndDirectImports)
            {
                var importingPart = partAndImports.Key;
                foreach (var import in partAndImports.Value)
                {
                    var importDefinitionBinding = import.Key;
                    var satisfyingPart = import.Value;
                    if (importDefinitionBinding.ImportingParameterRef != null && importingConstructorFilter(import) && importingConstructorComponents.AreInSameComponent(importingPart, satisfyingPart))
                    {
                        visited.Clear();
                        var path = PathExistsBetween(satisfyingPart, importingPart, getDirectLinksWithFilter(importingConstructorFilter), visited);
                        if (!path.IsEmpty)
                        {
                            path = path.Push(satisfyingPart).Push(partByPartType[importDefinitionBinding.ComposablePartTypeRef]);
                            yield return new ComposedPartDiagnostic(path, Strings.LoopInvolvingImportingCtorArgumentAndAllNonLazyImports);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// The strongly connected components of a filtered part graph, computed with an iterative form of Tarjan's algorithm.
        /// </summary>
        private sealed class StronglyConnectedComponents
        {
            private readonly Dictionary<ComposedPart, int> componentByPart;
            private readonly HashSet<int> cyclicComponents;

            private StronglyConnectedComponents(Dictionary<ComposedPart, int> componentByPart, HashSet<int> cyclicComponents)
            {
                this.componentByPart = componentByPart;
                this.cyclicComponents = cyclicComponents;
            }

            /// <summary>
            /// Gets a value indicating whether a path may lead from <paramref name="part"/> back to itself.
            /// </summary>
            internal bool MayBeOnCycle(ComposedPart part) => this.cyclicComponents.Contains(this.componentByPart[part]);

            internal bool AreInSameComponent(ComposedPart a, ComposedPart b) => this.componentByPart[a] == this.componentByPart[b];

            internal static StronglyConnectedComponents Compute(
                Dictionary<ComposedPart, IReadOnlyList<KeyValuePair<ImportDefinitionBinding, ComposedPart>>> graph,
                Func<KeyValuePair<ImportDefinitionBinding, ComposedPart>, bool> edgeFilter)
            {
                // Materialize the filtered adjacency lists once.
                var nodes = new List<ComposedPart>(graph.Count);
                var indexByPart = new Dictionary<ComposedPart, int>(graph.Count);
                foreach (ComposedPart part in graph.Keys)
                {
                    indexByPart.Add(part, nodes.Count);
                    nodes.Add(part);
                }

                var successors = new int[nodes.Count][];
                var selfEdge = new bool[nodes.Count];
                var scratch = new List<int>();
                for (int i = 0; i < nodes.Count; i++)
                {
                    scratch.Clear();
                    foreach (var edge in graph[nodes[i]])
                    {
                        if (edgeFilter(edge))
                        {
                            int target = indexByPart[edge.Value];
                            scratch.Add(target);
                            if (target == i)
                            {
                                selfEdge[i] = true;
                            }
                        }
                    }

                    successors[i] = scratch.ToArray();
                }

                var index = new int[nodes.Count];
                var lowLink = new int[nodes.Count];
                var onStack = new bool[nodes.Count];
                var component = new int[nodes.Count];
                for (int i = 0; i < index.Length; i++)
                {
                    index[i] = -1;
                }

                var tarjanStack = new Stack<int>();
                var callStack = new Stack<(int Node, int NextSuccessor)>();
                var cyclicComponents = new HashSet<int>();
                int nextIndex = 0;
                int nextComponent = 0;

                for (int root = 0; root < nodes.Count; root++)
                {
                    if (index[root] != -1)
                    {
                        continue;
                    }

                    index[root] = lowLink[root] = nextIndex++;
                    tarjanStack.Push(root);
                    onStack[root] = true;
                    callStack.Push((root, 0));

                    while (callStack.Count > 0)
                    {
                        var (node, nextSuccessor) = callStack.Pop();
                        int[] nodeSuccessors = successors[node];
                        bool descended = false;
                        while (nextSuccessor < nodeSuccessors.Length)
                        {
                            int successor = nodeSuccessors[nextSuccessor++];
                            if (index[successor] == -1)
                            {
                                callStack.Push((node, nextSuccessor));
                                index[successor] = lowLink[successor] = nextIndex++;
                                tarjanStack.Push(successor);
                                onStack[successor] = true;
                                callStack.Push((successor, 0));
                                descended = true;
                                break;
                            }
                            else if (onStack[successor])
                            {
                                lowLink[node] = Math.Min(lowLink[node], index[successor]);
                            }
                        }

                        if (descended)
                        {
                            continue;
                        }

                        if (lowLink[node] == index[node])
                        {
                            int size = 0;
                            int member;
                            do
                            {
                                member = tarjanStack.Pop();
                                onStack[member] = false;
                                component[member] = nextComponent;
                                size++;
                            }
                            while (member != node);

                            if (size > 1 || selfEdge[node])
                            {
                                cyclicComponents.Add(nextComponent);
                            }

                            nextComponent++;
                        }

                        if (callStack.Count > 0)
                        {
                            int parent = callStack.Peek().Node;
                            lowLink[parent] = Math.Min(lowLink[parent], lowLink[node]);
                        }
                    }
                }

                var componentByPart = new Dictionary<ComposedPart, int>(nodes.Count);
                for (int i = 0; i < nodes.Count; i++)
                {
                    componentByPart.Add(nodes[i], component[i]);
                }

                return new StronglyConnectedComponents(componentByPart, cyclicComponents);
            }
        }

        private static IEnumerable<ComposedPartDiagnostic> FindPartsInUncreatableSharingBoundaries(
            IEnumerable<ComposedPart> parts,
            ImmutableDictionary<ComposablePartDefinition, string> sharingBoundaryOverrides)
        {
            Requires.NotNull(parts, nameof(parts));
            Requires.NotNull(sharingBoundaryOverrides, nameof(sharingBoundaryOverrides));

            var partsList = new List<ComposedPart>(parts);
            if (!HasSharingBoundary(partsList, sharingBoundaryOverrides))
            {
                yield break;
            }

            var partsByDefinition = new Dictionary<ComposablePartDefinition, ComposedPart>(partsList.Count, ReferenceEquality<ComposablePartDefinition>.Default);
            foreach (ComposedPart part in partsList)
            {
                partsByDefinition.Add(part.Definition, part);
            }

            var pessimisticUnreachableParts = AnalyzeUnreachableParts(ImmutableHashSet<ComposedPart>.Empty);
            if (pessimisticUnreachableParts.Count == 0)
            {
                yield break;
            }

            var unreachableParts = AnalyzeUnreachableParts(pessimisticUnreachableParts);
            while (true)
            {
                var currentlyUnreachableParts = AnalyzeUnreachableParts(unreachableParts);
                currentlyUnreachableParts.ExceptWith(unreachableParts);
                if (currentlyUnreachableParts.Count == 0)
                {
                    break;
                }

                // Reject terminal groups first. Parts that merely depend on a rejected optional export
                // are reconsidered after that export is removed from the graph.
                var optionalDependencies = new Dictionary<ComposedPart, HashSet<ComposedPart>>(currentlyUnreachableParts.Count);
                foreach (ComposedPart part in currentlyUnreachableParts)
                {
                    var dependencies = new HashSet<ComposedPart>();
                    foreach (KeyValuePair<ImportDefinitionBinding, IReadOnlyList<ExportDefinitionBinding>> import in part.SatisfyingExportsByImport)
                    {
                        if (import.Key.ImportDefinition.Cardinality != ImportCardinality.ExactlyOne
                            && (!import.Key.IsExportFactory || import.Key.ImportDefinition.ExportFactorySharingBoundaries.Count == 0))
                        {
                            AddOptionalDependencies(import.Value, dependencies, partsByDefinition, currentlyUnreachableParts);
                        }
                    }

                    optionalDependencies.Add(part, dependencies);
                }

                var reachableDependenciesByPart = new Dictionary<ComposedPart, HashSet<ComposedPart>>(currentlyUnreachableParts.Count);
                foreach (ComposedPart part in currentlyUnreachableParts)
                {
                    reachableDependenciesByPart.Add(part, GetReachableDependencies(part));
                }

                foreach (var part in currentlyUnreachableParts)
                {
                    if (IsTerminalGroup(part, reachableDependenciesByPart))
                    {
                        unreachableParts.Add(part);
                    }
                }

                HashSet<ComposedPart> GetReachableDependencies(ComposedPart part)
                {
                    var reachableDependencies = new HashSet<ComposedPart> { part };
                    var pendingDependencies = new Stack<ComposedPart>();
                    pendingDependencies.Push(part);
                    while (pendingDependencies.Count > 0)
                    {
                        foreach (var dependency in optionalDependencies[pendingDependencies.Pop()])
                        {
                            if (reachableDependencies.Add(dependency))
                            {
                                pendingDependencies.Push(dependency);
                            }
                        }
                    }

                    return reachableDependencies;
                }
            }

            foreach (var part in unreachableParts)
            {
                yield return new ComposedPartDiagnostic(part, Strings.SharingBoundaryHasNoExportFactory, GetEffectiveSharingBoundary(part));
            }

            HashSet<ComposedPart> AnalyzeUnreachableParts(IReadOnlyCollection<ComposedPart> prunedOptionalExports)
            {
                // The query-directed search normally visits only scopes relevant to one part. Treat exhaustion
                // as non-reachability so an indeterminate part cannot survive to fail during activation.
                const int MaxScopesPerPart = 1024;

                var blockedParts = new HashSet<ComposedPart>();
                bool blockedPartsChanged;
                do
                {
                    blockedPartsChanged = false;
                    foreach (ComposedPart part in partsList)
                    {
                        if (blockedParts.Contains(part))
                        {
                            continue;
                        }

                        foreach (KeyValuePair<ImportDefinitionBinding, IReadOnlyList<ExportDefinitionBinding>> import in part.SatisfyingExportsByImport)
                        {
                            if (import.Key.ImportDefinition.Cardinality == ImportCardinality.ExactlyOne
                                && (!import.Key.IsExportFactory || import.Key.ImportDefinition.ExportFactorySharingBoundaries.Count == 0)
                                && !HasExactlyOneViableExport(import.Value, partsByDefinition, blockedParts, prunedOptionalExports))
                            {
                                blockedPartsChanged |= blockedParts.Add(part);
                                break;
                            }
                        }
                    }
                }
                while (blockedPartsChanged);

                var requiredSharingBoundaries = new Dictionary<ComposedPart, HashSet<string>>(partsList.Count);
                foreach (ComposedPart part in partsList)
                {
                    var boundaries = new HashSet<string>();
                    string? sharingBoundary = GetEffectiveSharingBoundary(part);
                    if (!string.IsNullOrEmpty(sharingBoundary))
                    {
                        boundaries.Add(sharingBoundary!);
                    }

                    requiredSharingBoundaries.Add(part, boundaries);
                }

                bool requirementsChanged;
                do
                {
                    requirementsChanged = false;
                    foreach (ComposedPart part in partsList)
                    {
                        if (blockedParts.Contains(part))
                        {
                            continue;
                        }

                        foreach (KeyValuePair<ImportDefinitionBinding, IReadOnlyList<ExportDefinitionBinding>> import in part.SatisfyingExportsByImport)
                        {
                            if (!import.Key.IsExportFactory || import.Key.ImportDefinition.ExportFactorySharingBoundaries.Count == 0)
                            {
                                requirementsChanged |= AddViableExportBoundaries(
                                    import.Value,
                                    import.Key.ImportDefinition.Cardinality,
                                    requiredSharingBoundaries[part],
                                    partsByDefinition,
                                    blockedParts,
                                    prunedOptionalExports,
                                    requiredSharingBoundaries);
                            }
                        }
                    }
                }
                while (requirementsChanged);

                var exportFactories = new List<(ComposedPart Owner, ImmutableHashSet<string> FreshBoundaries, List<ComposedPart> ExportedParts)>();
                foreach (ComposedPart factoryOwner in partsList)
                {
                    if (blockedParts.Contains(factoryOwner))
                    {
                        continue;
                    }

                    foreach (KeyValuePair<ImportDefinitionBinding, IReadOnlyList<ExportDefinitionBinding>> import in factoryOwner.SatisfyingExportsByImport)
                    {
                        if (!import.Key.IsExportFactory || import.Value.Count == 0)
                        {
                            continue;
                        }

                        var exportedParts = new List<ComposedPart>(import.Value.Count);
                        AddAvailableExportedParts(import.Value, exportedParts, partsByDefinition, blockedParts);

                        var freshBoundaries = ((ImmutableHashSet<string>)import.Key.ImportDefinition.ExportFactorySharingBoundaries).Remove(string.Empty);
                        exportFactories.Add((factoryOwner, freshBoundaries, exportedParts));
                    }
                }

                var unreachable = new HashSet<ComposedPart>();
                foreach (var part in partsList)
                {
                    string? sharingBoundary = GetEffectiveSharingBoundary(part);
                    if (!string.IsNullOrEmpty(sharingBoundary) && !IsPartReachable(part))
                    {
                        unreachable.Add(part);
                    }
                }

                return unreachable;

                bool IsPartReachable(ComposedPart targetPart)
                {
                    if (blockedParts.Contains(targetPart))
                    {
                        return false;
                    }

                    var relevantBoundaries = new HashSet<string>(requiredSharingBoundaries[targetPart]);
                    bool relevantBoundariesChanged;
                    do
                    {
                        relevantBoundariesChanged = false;
                        foreach (var exportFactory in exportFactories)
                        {
                            if (Overlaps(exportFactory.FreshBoundaries, relevantBoundaries))
                            {
                                relevantBoundariesChanged |= AddAll(relevantBoundaries, requiredSharingBoundaries[exportFactory.Owner]);
                                foreach (ComposedPart exportedPart in exportFactory.ExportedParts)
                                {
                                    relevantBoundariesChanged |= AddAll(relevantBoundaries, requiredSharingBoundaries[exportedPart]);
                                }
                            }
                        }
                    }
                    while (relevantBoundariesChanged);

                    string targetSharingBoundary = GetEffectiveSharingBoundary(targetPart)!;
                    bool targetBoundaryHasFactory = false;
                    foreach (var exportFactory in exportFactories)
                    {
                        if (exportFactory.FreshBoundaries.Contains(targetSharingBoundary) && exportFactory.ExportedParts.Count > 0)
                        {
                            targetBoundaryHasFactory = true;
                            break;
                        }
                    }

                    if (!targetBoundaryHasFactory)
                    {
                        return false;
                    }

                    var pendingScopes = new List<(ImmutableHashSet<string> AllBoundaries, ImmutableHashSet<string> FreshBoundaries)>
                    {
                        (ImmutableHashSet<string>.Empty, ImmutableHashSet<string>.Empty),
                    };
                    var exploredScopes = new List<(ImmutableHashSet<string> AllBoundaries, ImmutableHashSet<string> FreshBoundaries)>();
                    int discoveredScopeCount = 1;
                    while (pendingScopes.Count > 0)
                    {
                        int scopeIndex = 0;
                        for (int i = 1; i < pendingScopes.Count; i++)
                        {
                            if (pendingScopes[i].AllBoundaries.Count > pendingScopes[scopeIndex].AllBoundaries.Count)
                            {
                                scopeIndex = i;
                            }
                        }

                        var scope = pendingScopes[scopeIndex];
                        pendingScopes.RemoveAt(scopeIndex);
                        exploredScopes.Add(scope);
                        if (CanInstantiatePartInScope(targetPart, scope))
                        {
                            return true;
                        }

                        foreach (var exportFactory in exportFactories)
                        {
                            if (!CanInstantiatePartInScope(exportFactory.Owner, scope))
                            {
                                continue;
                            }

                            ImmutableHashSet<string> freshBoundaries = exportFactory.FreshBoundaries;
                            if (freshBoundaries.Count == 0 || !Overlaps(freshBoundaries, relevantBoundaries))
                            {
                                continue;
                            }

                            var allBoundaries = scope.AllBoundaries.Union(freshBoundaries);
                            var childScope = (AllBoundaries: allBoundaries, FreshBoundaries: freshBoundaries);
                            bool hasInstantiableTarget = false;
                            foreach (ComposedPart exportedPart in exportFactory.ExportedParts)
                            {
                                if (CanInstantiatePartInScope(exportedPart, childScope))
                                {
                                    hasInstantiableTarget = true;
                                    break;
                                }
                            }

                            if (!hasInstantiableTarget)
                            {
                                continue;
                            }

                            bool isDominated = false;
                            foreach (var existing in pendingScopes)
                            {
                                if (existing.FreshBoundaries.SetEquals(freshBoundaries) && allBoundaries.IsSubsetOf(existing.AllBoundaries))
                                {
                                    isDominated = true;
                                    break;
                                }
                            }

                            if (!isDominated)
                            {
                                foreach (var existing in exploredScopes)
                                {
                                    if (existing.FreshBoundaries.SetEquals(freshBoundaries) && allBoundaries.IsSubsetOf(existing.AllBoundaries))
                                    {
                                        isDominated = true;
                                        break;
                                    }
                                }
                            }

                            if (!isDominated)
                            {
                                if (discoveredScopeCount >= MaxScopesPerPart)
                                {
                                    return false;
                                }

                                for (int i = pendingScopes.Count - 1; i >= 0; i--)
                                {
                                    var existing = pendingScopes[i];
                                    if (existing.FreshBoundaries.SetEquals(freshBoundaries) && existing.AllBoundaries.IsSubsetOf(allBoundaries))
                                    {
                                        pendingScopes.RemoveAt(i);
                                    }
                                }

                                pendingScopes.Add(childScope);
                                discoveredScopeCount++;
                            }
                        }
                    }

                    return false;
                }

                bool CanInstantiatePartInScope(
                    ComposedPart part,
                    (ImmutableHashSet<string> AllBoundaries, ImmutableHashSet<string> FreshBoundaries) scope)
                {
                    if (blockedParts.Contains(part) || !IsSubsetOf(requiredSharingBoundaries[part], scope.AllBoundaries))
                    {
                        return false;
                    }

                    string? sharingBoundary = GetEffectiveSharingBoundary(part);
                    if (!part.Definition.IsShared)
                    {
                        return true;
                    }

                    return string.IsNullOrEmpty(sharingBoundary)
                        ? scope.AllBoundaries.Count == 0
                        : scope.FreshBoundaries.Contains(sharingBoundary!);
                }
            }

            string? GetEffectiveSharingBoundary(ComposedPart part)
            {
                if (!part.Definition.IsSharingBoundaryInferred)
                {
                    return part.Definition.SharingBoundary;
                }

                return sharingBoundaryOverrides.TryGetValue(part.Definition, out string? effectiveSharingBoundary)
                    ? effectiveSharingBoundary
                    : part.Definition.SharingBoundary;
            }
        }

        private static bool HasSharingBoundary(
            List<ComposedPart> parts,
            ImmutableDictionary<ComposablePartDefinition, string> sharingBoundaryOverrides)
        {
            foreach (ComposedPart part in parts)
            {
                string? sharingBoundary = part.Definition.IsSharingBoundaryInferred
                    && sharingBoundaryOverrides.TryGetValue(part.Definition, out string? effectiveSharingBoundary)
                        ? effectiveSharingBoundary
                        : part.Definition.SharingBoundary;
                if (!string.IsNullOrEmpty(sharingBoundary))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsTerminalGroup(
            ComposedPart part,
            Dictionary<ComposedPart, HashSet<ComposedPart>> reachableDependenciesByPart)
        {
            foreach (ComposedPart dependency in reachableDependenciesByPart[part])
            {
                if (!reachableDependenciesByPart[dependency].Contains(part))
                {
                    return false;
                }
            }

            return true;
        }

        private static void AddOptionalDependencies(
            IReadOnlyList<ExportDefinitionBinding> exports,
            HashSet<ComposedPart> dependencies,
            Dictionary<ComposablePartDefinition, ComposedPart> partsByDefinition,
            HashSet<ComposedPart> candidateDependencies)
        {
            if (exports is ImmutableList<ExportDefinitionBinding> immutableExports)
            {
                foreach (ExportDefinitionBinding export in immutableExports)
                {
                    AddOptionalDependency(export, dependencies, partsByDefinition, candidateDependencies);
                }
            }
            else
            {
                for (int i = 0; i < exports.Count; i++)
                {
                    AddOptionalDependency(exports[i], dependencies, partsByDefinition, candidateDependencies);
                }
            }
        }

        private static void AddOptionalDependency(
            ExportDefinitionBinding export,
            HashSet<ComposedPart> dependencies,
            Dictionary<ComposablePartDefinition, ComposedPart> partsByDefinition,
            HashSet<ComposedPart> candidateDependencies)
        {
            if (partsByDefinition.TryGetValue(export.PartDefinition, out ComposedPart? exportedPart)
                && candidateDependencies.Contains(exportedPart))
            {
                dependencies.Add(exportedPart);
            }
        }

        private static bool HasExactlyOneViableExport(
            IReadOnlyList<ExportDefinitionBinding> exports,
            Dictionary<ComposablePartDefinition, ComposedPart> partsByDefinition,
            HashSet<ComposedPart> blockedParts,
            IReadOnlyCollection<ComposedPart> prunedOptionalExports)
        {
            int viableExportCount = 0;
            if (exports is ImmutableList<ExportDefinitionBinding> immutableExports)
            {
                foreach (ExportDefinitionBinding export in immutableExports)
                {
                    if (IsViableExport(export, partsByDefinition, blockedParts, prunedOptionalExports) && ++viableExportCount > 1)
                    {
                        return false;
                    }
                }
            }
            else
            {
                for (int i = 0; i < exports.Count; i++)
                {
                    if (IsViableExport(exports[i], partsByDefinition, blockedParts, prunedOptionalExports) && ++viableExportCount > 1)
                    {
                        return false;
                    }
                }
            }

            return viableExportCount == 1;
        }

        private static bool AddViableExportBoundaries(
            IReadOnlyList<ExportDefinitionBinding> exports,
            ImportCardinality cardinality,
            HashSet<string> boundaries,
            Dictionary<ComposablePartDefinition, ComposedPart> partsByDefinition,
            HashSet<ComposedPart> blockedParts,
            IReadOnlyCollection<ComposedPart> prunedOptionalExports,
            Dictionary<ComposedPart, HashSet<string>> requiredSharingBoundaries)
        {
            bool changed = false;
            if (exports is ImmutableList<ExportDefinitionBinding> immutableExports)
            {
                foreach (ExportDefinitionBinding export in immutableExports)
                {
                    changed |= AddViableExportBoundaries(
                        export,
                        cardinality,
                        boundaries,
                        partsByDefinition,
                        blockedParts,
                        prunedOptionalExports,
                        requiredSharingBoundaries);
                }
            }
            else
            {
                for (int i = 0; i < exports.Count; i++)
                {
                    changed |= AddViableExportBoundaries(
                        exports[i],
                        cardinality,
                        boundaries,
                        partsByDefinition,
                        blockedParts,
                        prunedOptionalExports,
                        requiredSharingBoundaries);
                }
            }

            return changed;
        }

        private static bool AddViableExportBoundaries(
            ExportDefinitionBinding export,
            ImportCardinality cardinality,
            HashSet<string> boundaries,
            Dictionary<ComposablePartDefinition, ComposedPart> partsByDefinition,
            HashSet<ComposedPart> blockedParts,
            IReadOnlyCollection<ComposedPart> prunedOptionalExports,
            Dictionary<ComposedPart, HashSet<string>> requiredSharingBoundaries)
        {
            return IsViableExport(export, cardinality, partsByDefinition, blockedParts, prunedOptionalExports, out ComposedPart? exportedPart)
                && AddAll(boundaries, requiredSharingBoundaries[exportedPart]);
        }

        private static void AddAvailableExportedParts(
            IReadOnlyList<ExportDefinitionBinding> exports,
            List<ComposedPart> exportedParts,
            Dictionary<ComposablePartDefinition, ComposedPart> partsByDefinition,
            HashSet<ComposedPart> blockedParts)
        {
            if (exports is ImmutableList<ExportDefinitionBinding> immutableExports)
            {
                foreach (ExportDefinitionBinding export in immutableExports)
                {
                    AddAvailableExportedPart(export, exportedParts, partsByDefinition, blockedParts);
                }
            }
            else
            {
                for (int i = 0; i < exports.Count; i++)
                {
                    AddAvailableExportedPart(exports[i], exportedParts, partsByDefinition, blockedParts);
                }
            }
        }

        private static void AddAvailableExportedPart(
            ExportDefinitionBinding export,
            List<ComposedPart> exportedParts,
            Dictionary<ComposablePartDefinition, ComposedPart> partsByDefinition,
            HashSet<ComposedPart> blockedParts)
        {
            if (partsByDefinition.TryGetValue(export.PartDefinition, out ComposedPart? exportedPart)
                && !blockedParts.Contains(exportedPart))
            {
                exportedParts.Add(exportedPart);
            }
        }

        private static bool IsViableExport(
            ExportDefinitionBinding export,
            Dictionary<ComposablePartDefinition, ComposedPart> partsByDefinition,
            HashSet<ComposedPart> blockedParts,
            IReadOnlyCollection<ComposedPart> prunedOptionalExports)
        {
            return IsViableExport(export, ImportCardinality.ExactlyOne, partsByDefinition, blockedParts, prunedOptionalExports, out _);
        }

        private static bool IsViableExport(
            ExportDefinitionBinding export,
            ImportCardinality cardinality,
            Dictionary<ComposablePartDefinition, ComposedPart> partsByDefinition,
            HashSet<ComposedPart> blockedParts,
            IReadOnlyCollection<ComposedPart> prunedOptionalExports,
            [NotNullWhen(true)] out ComposedPart? exportedPart)
        {
            return partsByDefinition.TryGetValue(export.PartDefinition, out exportedPart)
                && !blockedParts.Contains(exportedPart)
                && (cardinality == ImportCardinality.ExactlyOne || !ContainsPart(prunedOptionalExports, exportedPart));
        }

        private static bool ContainsPart(IReadOnlyCollection<ComposedPart> parts, ComposedPart part)
        {
            return parts switch
            {
                HashSet<ComposedPart> hashSet => hashSet.Contains(part),
                ImmutableHashSet<ComposedPart> immutableHashSet => immutableHashSet.Contains(part),
                _ => Enumerable.Contains(parts, part),
            };
        }

        private static bool AddAll(HashSet<string> target, HashSet<string> source)
        {
            bool changed = false;
            foreach (string value in source)
            {
                changed |= target.Add(value);
            }

            return changed;
        }

        private static bool Overlaps(ImmutableHashSet<string> first, HashSet<string> second)
        {
            foreach (string value in first)
            {
                if (second.Contains(value))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsSubsetOf(HashSet<string> first, ImmutableHashSet<string> second)
        {
            foreach (string value in first)
            {
                if (!second.Contains(value))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Returns a map of those MEF parts that are missing explicit sharing boundaries, and the sharing boundary that can be inferred.
        /// </summary>
        /// <param name="partBuilders">The part builders to build the map for.</param>
        /// <returns>A map of those parts with inferred boundaries where the key is the part and the value is its designated sharing boundary.</returns>
        private static ImmutableDictionary<ComposablePartDefinition, string> ComputeInferredSharingBoundaries(IEnumerable<PartBuilder> partBuilders)
        {
            Requires.NotNull(partBuilders, nameof(partBuilders));

            var sharingBoundariesAndMetadata = ComputeSharingBoundaryMetadata(partBuilders);

            var sharingBoundaryOverrides = ImmutableDictionary.CreateBuilder<ComposablePartDefinition, string>(ReferenceEquality<ComposablePartDefinition>.Default);
            foreach (PartBuilder partBuilder in partBuilders)
            {
                if (partBuilder.PartDefinition.IsSharingBoundaryInferred)
                {
                    // ALGORITHM selects: the ONE sharing boundary that
                    // * FILTER 1: does not create ANY of the others
                    // * FILTER 2: can reach ALL the others by following UP the sharing boundary export factory chains.
                    var filter = from boundary in partBuilder.RequiredSharingBoundaries
                                 let others = partBuilder.RequiredSharingBoundaries.ToImmutableHashSet().Remove(boundary)
                                 where !others.Any(other => sharingBoundariesAndMetadata[other].ParentBoundariesUnion.Contains(boundary)) // filter 1
                                 where others.All(other => sharingBoundariesAndMetadata[boundary].ParentBoundariesIntersection.Contains(other)) // filter 2
                                 select boundary;
                    var qualifyingSharingBoundaries = filter.ToList();

                    if (qualifyingSharingBoundaries.Count == 1)
                    {
                        sharingBoundaryOverrides.Add(partBuilder.PartDefinition, qualifyingSharingBoundaries[0]);
                    }
                    else if (qualifyingSharingBoundaries.Count > 1)
                    {
                        throw new CompositionFailedException(
                            string.Format(
                                CultureInfo.CurrentCulture,
                                Strings.UnableToDeterminePrimarySharingBoundary,
                                partBuilder.PartDefinition.TypeRef.FullName));
                    }
                }
            }

            return sharingBoundaryOverrides.ToImmutable();
        }

        /// <summary>
        /// Constructs a map of all sharing boundaries and information about the boundaries that create them.
        /// </summary>
        /// <param name="partBuilders">A set of part builders.</param>
        /// <returns>A map where the key is the name of a sharing boundary and the value is its metadata.</returns>
        private static ImmutableDictionary<string, SharingBoundaryMetadata> ComputeSharingBoundaryMetadata(IEnumerable<PartBuilder> partBuilders)
        {
            Requires.NotNull(partBuilders, nameof(partBuilders));

            // First build up a dictionary of all sharing boundaries and the parent boundaries that consistently exist.
            var sharingBoundaryExportFactories = from partBuilder in partBuilders
                                                 from import in partBuilder.PartDefinition.Imports
                                                 from sharingBoundary in import.ImportDefinition.ExportFactorySharingBoundaries
                                                 select new { ParentSharingBoundaries = partBuilder.RequiredSharingBoundaries, ChildSharingBoundary = sharingBoundary };
            var childSharingBoundariesAndTheirParents = ImmutableDictionary.CreateBuilder<string, SharingBoundaryMetadata>();
            foreach (var parentChild in sharingBoundaryExportFactories)
            {
                SharingBoundaryMetadata? priorMetadata, newMetadata;
                if (childSharingBoundariesAndTheirParents.TryGetValue(parentChild.ChildSharingBoundary, out priorMetadata))
                {
                    newMetadata = priorMetadata.AdditionalFactoryEncountered(parentChild.ParentSharingBoundaries);
                }
                else
                {
                    newMetadata = SharingBoundaryMetadata.InitialFactoryEncountered(parentChild.ParentSharingBoundaries);
                }

                childSharingBoundariesAndTheirParents[parentChild.ChildSharingBoundary] = newMetadata;
            }

            return childSharingBoundariesAndTheirParents.ToImmutable();
        }

        public XDocument CreateDgml()
        {
            return CreateDgml(this.Parts);
        }

        private static XDocument CreateDgml(ISet<ComposedPart> parts)
        {
            Requires.NotNull(parts, nameof(parts));

            XElement nodes, links;
            var dgml = Dgml.Create(out nodes, out links, direction: "RightToLeft")
                .WithStyle(
                    "ExportFactory",
                    new Dictionary<string, string?>
                    {
                        { "StrokeDashArray", "2,2" },
                    },
                    "Link")
                .WithStyle(
                    "VsMEFBuiltIn",
                    new Dictionary<string, string?>
                    {
                        { "Visibility", "Hidden" },
                    });

            foreach (string? sharingBoundary in parts.Select(p => p.Definition.SharingBoundary).Distinct())
            {
                if (!string.IsNullOrEmpty(sharingBoundary))
                {
                    nodes.Add(Dgml.Node(sharingBoundary, sharingBoundary, "Expanded"));
                }
            }

            foreach (var part in parts)
            {
                var node = Dgml.Node(part.Definition.Id, ReflectionHelpers.GetTypeName(part.Definition.Type, false, true, null, null));
                if (!string.IsNullOrEmpty(part.Definition.SharingBoundary))
                {
                    node.ContainedBy(part.Definition.SharingBoundary!, dgml);
                }

                string[]? partDgmlCategories;
                if (part.Definition.Metadata.TryGetValue(CompositionConstants.DgmlCategoryPartMetadataName, out partDgmlCategories))
                {
                    node = node.WithCategories(partDgmlCategories);
                }

                nodes.Add(node);
                foreach (var import in part.SatisfyingExports.Keys)
                {
                    foreach (ExportDefinitionBinding export in part.SatisfyingExports[import])
                    {
                        string? linkLabel = !export.ExportedValueTypeRef.Equals(export.PartDefinition.TypeRef)
                            ? export.ExportedValueType.ToString()
                            : null;
                        var link = Dgml.Link(export.PartDefinition.Id, part.Definition.Id, linkLabel);
                        if (import.IsExportFactory)
                        {
                            link = link.WithCategories("ExportFactory");
                        }

                        links.Add(link);
                    }
                }
            }

            return dgml;
        }

        [DebuggerDisplay("{" + nameof(PartDefinition) + "." + nameof(ComposablePartDefinition.Type) + ".Name}")]
        private class PartBuilder
        {
            internal PartBuilder(ComposablePartDefinition partDefinition, ImmutableDictionary<ImportDefinitionBinding, IReadOnlyList<ExportDefinitionBinding>> importedParts)
            {
                Requires.NotNull(partDefinition, nameof(partDefinition));
                Requires.NotNull(importedParts, nameof(importedParts));

                this.PartDefinition = partDefinition;
                this.RequiredSharingBoundaries = ImmutableHashSet.CreateBuilder<string>();
                this.SatisfyingExports = importedParts;
                this.ImportingParts = new HashSet<PartBuilder>();
            }

            /// <summary>
            /// Gets or sets the part definition tracked by this instance.
            /// </summary>
            public ComposablePartDefinition PartDefinition { get; set; }

            /// <summary>
            /// Gets the sharing boundaries required to instantiate this part.
            /// </summary>
            /// <remarks>
            /// This is the union of the part's own explicitly declared sharing boundary
            /// and the boundaries of all parts it imports (transitively).
            /// </remarks>
            public ISet<string> RequiredSharingBoundaries { get; private set; }

            /// <summary>
            /// Gets the set of parts that import this one.
            /// </summary>
            public HashSet<PartBuilder> ImportingParts { get; private set; }

            /// <summary>
            /// Gets the set of parts imported by this one.
            /// </summary>
            public ImmutableDictionary<ImportDefinitionBinding, IReadOnlyList<ExportDefinitionBinding>> SatisfyingExports { get; private set; }

            public void ApplySharingBoundary()
            {
                this.ApplySharingBoundary(this.PartDefinition.SharingBoundary);
            }

            private void ApplySharingBoundary(string? sharingBoundary)
            {
                if (!string.IsNullOrEmpty(sharingBoundary))
                {
                    if (this.RequiredSharingBoundaries.Add(sharingBoundary!))
                    {
                        // Since this is new to us, be sure that all our importers belong to this sharing boundary as well.
                        foreach (var importingPart in this.ImportingParts)
                        {
                            importingPart.ApplySharingBoundary(sharingBoundary);
                        }
                    }
                }
            }

            public void ReportImportingPart(PartBuilder part)
            {
                this.ImportingParts.Add(part);
            }
        }

        [DebuggerDisplay("{Name}")]
        private class SharingBoundaryTree
        {
            public SharingBoundaryTree(string name, ImmutableHashSet<SharingBoundaryTree> children)
            {
                Requires.NotNull(name, nameof(name));
                Requires.NotNull(children, nameof(children));

                this.Name = name;
                this.Children = children;
            }

            public string Name { get; private set; }

            [DebuggerBrowsable(DebuggerBrowsableState.RootHidden)]
            public ImmutableHashSet<SharingBoundaryTree> Children { get; private set; }
        }

        private class SharingBoundaryMetadata
        {
            private SharingBoundaryMetadata(ISet<string> initialParentBoundaries)
            {
                Requires.NotNull(initialParentBoundaries, nameof(initialParentBoundaries));

                this.ParentBoundariesUnion = initialParentBoundaries.ToImmutableHashSet();
                this.ParentBoundariesIntersection = this.ParentBoundariesUnion;
            }

            private SharingBoundaryMetadata(ImmutableHashSet<string> parentBoundariesUnion, ImmutableHashSet<string> parentBoundariesIntersection)
            {
                Requires.NotNull(parentBoundariesUnion, nameof(parentBoundariesUnion));
                Requires.NotNull(parentBoundariesIntersection, nameof(parentBoundariesIntersection));

                this.ParentBoundariesUnion = parentBoundariesUnion;
                this.ParentBoundariesIntersection = parentBoundariesIntersection;
            }

            /// <summary>
            /// Gets the set of parent boundaries that MAY be present at the construction of this sharing boundary.
            /// </summary>
            internal ImmutableHashSet<string> ParentBoundariesUnion { get; private set; }

            /// <summary>
            /// Gets the set of parent boundaries that ARE always present at the construction of this sharing boundary.
            /// </summary>
            internal ImmutableHashSet<string> ParentBoundariesIntersection { get; private set; }

            internal static SharingBoundaryMetadata InitialFactoryEncountered(ISet<string> parentBoundaries)
            {
                return new SharingBoundaryMetadata(parentBoundaries);
            }

            internal SharingBoundaryMetadata AdditionalFactoryEncountered(ISet<string> parentBoundaries)
            {
                return new SharingBoundaryMetadata(
                    this.ParentBoundariesUnion.Union(parentBoundaries),
                    this.ParentBoundariesIntersection.Intersect(parentBoundaries));
            }
        }

        internal class ExportDefinitionPracticallyEqual : IEqualityComparer<ExportDefinition>
        {
            internal static ExportDefinitionPracticallyEqual Default = new ExportDefinitionPracticallyEqual();

            private ExportDefinitionPracticallyEqual()
            {
            }

            public bool Equals(ExportDefinition? x, ExportDefinition? y)
            {
                if (x == y)
                {
                    return true;
                }

                if (x is null || y is null)
                {
                    return false;
                }

                return string.Equals(x.ContractName, y.ContractName, StringComparison.Ordinal)
                    && string.Equals(x.Metadata.GetValueOrDefault(CompositionConstants.ExportTypeIdentityMetadataName) as string, y.Metadata.GetValueOrDefault(CompositionConstants.ExportTypeIdentityMetadataName) as string, StringComparison.Ordinal);
            }

            public int GetHashCode(ExportDefinition obj)
            {
                return obj.ContractName.GetHashCode();
            }
        }

        private class ReferenceEquality<T> : IEqualityComparer<T>
            where T : class
        {
            internal static readonly ReferenceEquality<T> Default = new ReferenceEquality<T>();

            private ReferenceEquality()
            {
            }

            public bool Equals(T? x, T? y)
            {
                return ReferenceEquals(x, y);
            }

            public int GetHashCode(T obj)
            {
                return RuntimeHelpers.GetHashCode(obj);
            }
        }
    }
}
