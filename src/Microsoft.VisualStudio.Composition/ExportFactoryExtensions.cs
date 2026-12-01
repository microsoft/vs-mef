// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Microsoft.VisualStudio.Composition
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// Extension methods for export factories.
    /// </summary>
    public static class ExportFactoryExtensions
    {
        /// <summary>
        /// Creates an export whose lifetime may be ended asynchronously.
        /// </summary>
        /// <typeparam name="T">The type of the exported value.</typeparam>
        /// <param name="exportFactory">The export factory.</param>
        /// <returns>The created export.</returns>
        /// <remarks>
        /// When <paramref name="exportFactory"/> was not created by VS MEF,
        /// <see cref="AsyncDisposableExport{T}.DisposeAsync"/> disposes the export synchronously.
        /// </remarks>
        public static AsyncDisposableExport<T> CreateAsyncDisposableExport<T>(this System.Composition.ExportFactory<T> exportFactory)
        {
            Requires.NotNull(exportFactory, nameof(exportFactory));

            if (exportFactory is ExportFactory.IExportLifetimeFactory lifetimeFactory)
            {
                return CreateAsyncDisposableExport<T>(lifetimeFactory);
            }

            System.Composition.Export<T> export = exportFactory.CreateExport();
            return new AsyncDisposableExport<T>(export.Value, export);
        }

        /// <inheritdoc cref="CreateAsyncDisposableExport{T}(System.Composition.ExportFactory{T})"/>
        public static AsyncDisposableExport<T> CreateAsyncDisposableExport<T>(this System.ComponentModel.Composition.ExportFactory<T> exportFactory)
        {
            Requires.NotNull(exportFactory, nameof(exportFactory));

            if (exportFactory is ExportFactory.IExportLifetimeFactory lifetimeFactory)
            {
                return CreateAsyncDisposableExport<T>(lifetimeFactory);
            }

            System.ComponentModel.Composition.ExportLifetimeContext<T> export = exportFactory.CreateExport();
            return new AsyncDisposableExport<T>(export.Value, export);
        }

        private static AsyncDisposableExport<T> CreateAsyncDisposableExport<T>(ExportFactory.IExportLifetimeFactory lifetimeFactory)
        {
            KeyValuePair<object?, IDisposable?> valueAndLifetime = lifetimeFactory.CreateExportLifetime();
            return new AsyncDisposableExport<T>(ExportFactory.CastValue<T>(valueAndLifetime.Key), valueAndLifetime.Value);
        }
    }
}
