using System.Numerics;

namespace FilmSenseStudio.Model.Context;

/// <summary>Provides complex index N(lambda) for a referenced layer (used by EMA/Coupled materials).</summary>
public interface IOpticalContext
{
    bool TryGetLayerN(int layerIndex, out Complex[] N);
}
