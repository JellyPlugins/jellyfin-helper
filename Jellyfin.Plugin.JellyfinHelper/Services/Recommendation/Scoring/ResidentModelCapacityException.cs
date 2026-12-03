using System;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

/// <summary>Only a new resident personal model is deferred; read-side scoring can still use the shared model.</summary>
internal sealed class ResidentModelCapacityException : InvalidOperationException
{
    /// <summary>Initializes a new instance of the <see cref="ResidentModelCapacityException"/> class without removing models or evidence.</summary>
    public ResidentModelCapacityException()
        : base("Resident personal-model capacity is full; new materialization is deferred without removing models or history.")
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ResidentModelCapacityException"/> class with an explanatory message.</summary>
    /// <param name="message">The reason for deferring personal model materialization.</param>
    public ResidentModelCapacityException(string? message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ResidentModelCapacityException"/> class retaining its original cause.</summary>
    /// <param name="message">The reason for deferral.</param>
    /// <param name="innerException">The original failure.</param>
    public ResidentModelCapacityException(string? message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
