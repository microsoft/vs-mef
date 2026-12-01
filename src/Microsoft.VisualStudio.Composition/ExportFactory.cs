// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Microsoft.VisualStudio.Composition
{
    using System;
    using System.Collections.Generic;
    using System.Reflection;
    using Microsoft.VisualStudio.Composition.Reflection;

    internal static class ExportFactory
    {
        private const string ExportFactoryV1FullName = "System.ComponentModel.Composition.ExportFactory";
        private const string ExportFactoryV2FullName = "System.Composition.ExportFactory";

        /// <summary>
        /// Implemented by export factories created by VS MEF to expose the lifetime of each created export.
        /// </summary>
        internal interface IExportLifetimeFactory
        {
            /// <summary>
            /// Creates an exported value.
            /// </summary>
            /// <returns>The exported value and the object that ends its lifetime when disposed, if any.</returns>
            KeyValuePair<object?, IDisposable?> CreateExportLifetime();
        }

        /// <summary>
        /// Creates a VS MEF implementation of a .NET MEF or NuGet MEF export factory type.
        /// </summary>
        /// <param name="exportFactoryType">The constructed <c>ExportFactory</c> type to create an instance of.</param>
        /// <param name="valueFactory">Creates each exported value and the object that ends its lifetime.</param>
        /// <param name="metadata">The strongly-typed metadata, when <paramref name="exportFactoryType"/> has a metadata type argument.</param>
        /// <returns>
        /// An instance of a type derived from <paramref name="exportFactoryType"/> that implements <see cref="IExportLifetimeFactory"/>,
        /// or <see langword="null"/> if <paramref name="exportFactoryType"/> is not a recognized export factory type.
        /// </returns>
        internal static object? TryCreate(Type exportFactoryType, Func<KeyValuePair<object?, IDisposable?>> valueFactory, object? metadata)
        {
            Requires.NotNull(exportFactoryType, nameof(exportFactoryType));
            Requires.NotNull(valueFactory, nameof(valueFactory));

            if (!exportFactoryType.IsConstructedGenericType)
            {
                return null;
            }

            Type genericTypeDefinition = exportFactoryType.GetGenericTypeDefinition();
            Type? implementationTypeDefinition =
                genericTypeDefinition == typeof(System.Composition.ExportFactory<>) ? typeof(ExportFactoryV2<>) :
                genericTypeDefinition == typeof(System.Composition.ExportFactory<,>) ? typeof(ExportFactoryV2<,>) :
                genericTypeDefinition == typeof(System.ComponentModel.Composition.ExportFactory<>) ? typeof(ExportFactoryV1<>) :
                genericTypeDefinition == typeof(System.ComponentModel.Composition.ExportFactory<,>) ? typeof(ExportFactoryV1<,>) :
                null;
            if (implementationTypeDefinition is null)
            {
                return null;
            }

            Type[] typeArguments = exportFactoryType.GenericTypeArguments;
            Type implementationType = implementationTypeDefinition.MakeGenericType(typeArguments);
            return typeArguments.Length == 1
                ? Activator.CreateInstance(implementationType, valueFactory)
                : Activator.CreateInstance(implementationType, valueFactory, metadata);
        }

        /// <summary>
        /// Casts an exported value to the type exported by an export factory.
        /// </summary>
        /// <typeparam name="T">The type exported by the export factory.</typeparam>
        /// <param name="value">The exported value.</param>
        /// <returns>The exported value, or the default value of <typeparamref name="T"/> if <paramref name="value"/> is <see langword="null"/>.</returns>
        internal static T CastValue<T>(object? value) => value is null ? default! : (T)value;

        internal static bool IsExportFactoryType(this Type type)
        {
            return IsExportFactoryTypeV1(type) || IsExportFactoryTypeV2(type);
        }

        internal static bool IsExportFactoryType(this TypeRef type)
        {
            return IsExportFactoryTypeV1(type) || IsExportFactoryTypeV2(type);
        }

        internal static bool IsExportFactoryTypeV1(this Type type)
        {
            if (type != null && type.GetTypeInfo().IsGenericType)
            {
                var typeDefinition = type.GetGenericTypeDefinition();
                if (typeDefinition.FullName?.StartsWith(ExportFactoryV1FullName, StringComparison.Ordinal) ?? false)
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool IsExportFactoryTypeV1(this TypeRef type)
        {
            if (type is object)
            {
                int arity = type.GenericTypeParameterCount + type.GenericTypeArguments.Length;
                if (arity > 0 && arity <= 2)
                {
                    if (type.FullName?.StartsWith(ExportFactoryV1FullName, StringComparison.Ordinal) ?? false)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        internal static bool IsExportFactoryTypeV2(this Type type)
        {
            if (type != null && type.GetTypeInfo().IsGenericType)
            {
                var typeDefinition = type.GetGenericTypeDefinition();
                if (typeDefinition.FullName?.StartsWith(ExportFactoryV2FullName, StringComparison.Ordinal) ?? false)
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool IsExportFactoryTypeV2(this TypeRef type)
        {
            if (type is object)
            {
                int arity = type.GenericTypeParameterCount + type.GenericTypeArguments.Length;
                if (arity > 0 && arity <= 2)
                {
                    if (type.FullName?.StartsWith(ExportFactoryV2FullName, StringComparison.Ordinal) ?? false)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static Func<Tuple<T, Action>> CreateExportCreator<T>(Func<KeyValuePair<object?, IDisposable?>> valueFactory)
        {
            return () =>
            {
                KeyValuePair<object?, IDisposable?> valueAndLifetime = valueFactory();
                return new Tuple<T, Action>(CastValue<T>(valueAndLifetime.Key), valueAndLifetime.Value is null ? null! : new Action(valueAndLifetime.Value.Dispose));
            };
        }

        private sealed class ExportFactoryV1<T> : System.ComponentModel.Composition.ExportFactory<T>, IExportLifetimeFactory
        {
            private readonly Func<KeyValuePair<object?, IDisposable?>> valueFactory;

            public ExportFactoryV1(Func<KeyValuePair<object?, IDisposable?>> valueFactory)
                : base(CreateExportCreator<T>(valueFactory))
            {
                this.valueFactory = valueFactory;
            }

            public KeyValuePair<object?, IDisposable?> CreateExportLifetime() => this.valueFactory();
        }

        private sealed class ExportFactoryV1<T, TMetadata> : System.ComponentModel.Composition.ExportFactory<T, TMetadata>, IExportLifetimeFactory
        {
            private readonly Func<KeyValuePair<object?, IDisposable?>> valueFactory;

            public ExportFactoryV1(Func<KeyValuePair<object?, IDisposable?>> valueFactory, TMetadata metadata)
                : base(CreateExportCreator<T>(valueFactory), metadata)
            {
                this.valueFactory = valueFactory;
            }

            public KeyValuePair<object?, IDisposable?> CreateExportLifetime() => this.valueFactory();
        }

        private sealed class ExportFactoryV2<T> : System.Composition.ExportFactory<T>, IExportLifetimeFactory
        {
            private readonly Func<KeyValuePair<object?, IDisposable?>> valueFactory;

            public ExportFactoryV2(Func<KeyValuePair<object?, IDisposable?>> valueFactory)
                : base(CreateExportCreator<T>(valueFactory))
            {
                this.valueFactory = valueFactory;
            }

            public KeyValuePair<object?, IDisposable?> CreateExportLifetime() => this.valueFactory();
        }

        private sealed class ExportFactoryV2<T, TMetadata> : System.Composition.ExportFactory<T, TMetadata>, IExportLifetimeFactory
        {
            private readonly Func<KeyValuePair<object?, IDisposable?>> valueFactory;

            public ExportFactoryV2(Func<KeyValuePair<object?, IDisposable?>> valueFactory, TMetadata metadata)
                : base(CreateExportCreator<T>(valueFactory), metadata)
            {
                this.valueFactory = valueFactory;
            }

            public KeyValuePair<object?, IDisposable?> CreateExportLifetime() => this.valueFactory();
        }
    }
}
