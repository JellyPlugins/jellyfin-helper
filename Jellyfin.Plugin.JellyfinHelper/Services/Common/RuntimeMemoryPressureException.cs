using System;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Common;

/// <summary>Only confirmed runtime memory pressure defers admission; unexpected sampler failures retain their own identity.</summary>
internal sealed class RuntimeMemoryPressureException : InvalidOperationException
{
    /// <summary>Initializes a new instance of the <see cref="RuntimeMemoryPressureException"/> class without changing retained results or evidence.</summary>
    public RuntimeMemoryPressureException()
        : base("New recommendation/provider work deferred under runtime memory pressure; existing results and evidence remain retained.")
    {
    }

    /// <summary>Initializes a new instance of the <see cref="RuntimeMemoryPressureException"/> class with its admission reason.</summary>
    /// <param name="message">The reason for deferring admission.</param>
    public RuntimeMemoryPressureException(string? message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="RuntimeMemoryPressureException"/> class retaining its original cause.</summary>
    /// <param name="message">The reason for deferral.</param>
    /// <param name="innerException">The original cause.</param>
    public RuntimeMemoryPressureException(string? message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
