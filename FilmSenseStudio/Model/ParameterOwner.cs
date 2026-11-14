#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;

namespace FilmSenseStudio.Model;

/// <summary>
/// Base for objects that own <see cref="Parameter"/>s: every <see cref="Parameter"/>-typed property tagged with
/// <see cref="ParamAttribute"/> is found by reflection, in declaration order (which is also the editor's row order).
/// </summary>
public abstract class ParameterOwner
{
    private PropertyInfo[] _tagged;

    protected IReadOnlyList<PropertyInfo> ParameterProps => _tagged ??= FindTagged(GetType());

    private static PropertyInfo[] FindTagged(Type t)
    {
        var found = new List<PropertyInfo>();
        foreach (var pi in t.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            if (pi.PropertyType == typeof(Parameter) && Attribute.IsDefined(pi, typeof(ParamAttribute)))
                found.Add(pi);
        return found.ToArray();
    }

    [JsonIgnore]
    public virtual IReadOnlyList<Parameter> Parameters
    {
        get
        {
            var props = ParameterProps;
            var list = new List<Parameter>(props.Count);
            foreach (var pi in props) list.Add((Parameter)pi.GetValue(this));
            return list;
        }
    }

    /// <summary>
    /// Fit flag of the whole group (true when every parameter fits); setting it sets each parameter. Never
    /// serialized: on load its setter would overwrite the individual Fit flags.
    /// </summary>
    [JsonIgnore]
    public bool Fit
    {
        get => Parameters.All(p => p.Fit);
        set
        {
            foreach (var p in Parameters) p.Fit = value;
        }
    }

    /// <summary>A new <typeparamref name="T"/> holding copies of this object's tagged parameters.</summary>
    public virtual T DeepClone<T>() where T : ParameterOwner, new()
    {
        var copy = new T();
        foreach (var (mine, theirs) in ParameterProps.Zip(copy.ParameterProps))
            theirs.SetValue(copy, ((Parameter)mine.GetValue(this)).DeepClone());
        return copy;
    }
}
