// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Microsoft.VisualStudio.Composition
{
    using System;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// An export created by an export factory whose lifetime may be ended synchronously or asynchronously.
    /// </summary>
    /// <typeparam name="T">The type of the exported value.</typeparam>
    /// <remarks>
    /// When the export factory creates a new sharing boundary, the lifetime of the export is the lifetime of that sharing boundary.
    /// Disposing the export disposes every part that belongs to the sharing boundary.
    /// Obtain instances from <see cref="ExportFactoryExtensions.CreateAsyncDisposableExport{T}(System.Composition.ExportFactory{T})"/>
    /// or <see cref="ExportFactoryExtensions.CreateAsyncDisposableExport{T}(System.ComponentModel.Composition.ExportFactory{T})"/>.
    /// </remarks>
    public sealed class AsyncDisposableExport<T> : IDisposable, IAsyncDisposable
    {
        private IDisposable? lifetime;

        /// <summary>
        /// Initializes a new instance of the <see cref="AsyncDisposableExport{T}"/> class.
        /// </summary>
        /// <param name="value">The exported value.</param>
        /// <param name="lifetime">The object that ends the lifetime of the export when disposed, if any.</param>
        internal AsyncDisposableExport(T value, IDisposable? lifetime)
        {
            this.Value = value;
            this.lifetime = lifetime;
        }

        /// <summary>
        /// Gets the exported value.
        /// </summary>
        public T Value { get; }

        /// <summary>
        /// Synchronously ends the lifetime of the export.
        /// </summary>
        /// <remarks>
        /// Parts that implement only <see cref="IAsyncDisposable"/> are disposed by blocking until their asynchronous disposal completes.
        /// </remarks>
        public void Dispose()
        {
            Interlocked.Exchange(ref this.lifetime, null)?.Dispose();
        }

        /// <summary>
        /// Asynchronously ends the lifetime of the export.
        /// </summary>
        /// <returns>A task that completes when the parts owned by the export have been disposed.</returns>
        /// <remarks>
        /// Parts that implement <see cref="IAsyncDisposable"/> are disposed by awaiting <see cref="IAsyncDisposable.DisposeAsync"/>.
        /// </remarks>
        public ValueTask DisposeAsync()
        {
            IDisposable? lifetime = Interlocked.Exchange(ref this.lifetime, null);
            if (lifetime is IAsyncDisposable asyncDisposable)
            {
                return asyncDisposable.DisposeAsync();
            }

            lifetime?.Dispose();
            return default;
        }
    }
}
