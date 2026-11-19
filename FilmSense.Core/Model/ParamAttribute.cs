using System;

namespace FilmSenseStudio.Model;

/// <summary>Tags a <see cref="Parameter"/> property so <see cref="ParameterOwner"/> lists it (declaration order).</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ParamAttribute : Attribute
{
    public ParamAttribute(string? display = null)
    {
        Display = display;
    }

    /// <summary>Optional display label.</summary>
    public string? Display { get; }
}
