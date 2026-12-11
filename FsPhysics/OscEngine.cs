using System.Collections.Concurrent;
using FilmSenseStudio.Analysis;
using Newtonsoft.Json;

namespace FsPhysics;

/// <summary>
/// The oscillator-set network's training curves for Python (pythonnet): one handle per family of
/// Assets\ML\oscnet_recipes.json. <see cref="Generate"/> samples rows with the app's own sampler and oscillator code;
/// <see cref="Eps"/> and <see cref="Features"/> are the references the trainer checks its own curve and input code
/// against. Arrays are raw addresses (numpy .ctypes.data) of contiguous buffers, as in <see cref="Engine"/>.
/// </summary>
public static class OscEngine
{
    private static readonly ConcurrentDictionary<int, OscillatorSetSampler> Samplers = new();
    private static int _next;

    public static string Families(string recipePath) => string.Join(",", OscillatorSetRecipe.Load(recipePath).Families.Keys);

    public static int Create(string recipePath, string family)
    {
        int h = Interlocked.Increment(ref _next);
        Samplers[h] = new OscillatorSetSampler(OscillatorSetRecipe.Load(recipePath), family);
        return h;
    }

    /// <summary>
    /// The family's layout as JSON: grid (eV), leds (eV, ascending), labels [{name, lo, hi, dist, isSwitch, switch}] in
    /// row order, terms [{type, prefix, switch}] in oscillator order, and the input constants of
    /// <see cref="OscillatorNetInput"/>.
    /// </summary>
    public static string Spec(int handle)
    {
        var s = Samplers[handle];
        return JsonConvert.SerializeObject(new
        {
            family = s.Family,
            grid = s.GridEv,
            leds = s.LedEv,
            labels = s.Labels.Select(l => new
            {
                name = l.Name,
                lo = l.Range?.Lo ?? 0.0,
                hi = l.Range?.Hi ?? 1.0,
                dist = l.Range?.Dist ?? "uniform",
                isSwitch = l.IsSwitch,
                @switch = l.Switch,
            }),
            terms = s.Terms.Select(t => new { type = t.Type, prefix = t.Prefix, @switch = t.Switch }),
            input = new
            {
                channels = OscillatorNetInput.Channels,
                eps2Scale = OscillatorNetInput.Eps2Scale,
                divide = OscillatorNetInput.Divide,
                gapCapEv = OscillatorNetInput.GapCapEv,
            },
        });
    }

    /// <summary>
    /// Rows <paramref name="first"/> .. first + n − 1 of stream <paramref name="seed"/>: labels (n × L float64), meta
    /// (n × 3 float64: window low, window top, 1 when seen through the LEDs), eps (n × 2G float32: ε₁ then ε₂ on the grid)
    /// and led (n × 2K float32: ε₁ then ε₂ at the LEDs). Returns the number of draws it took (acceptance = n / draws).
    /// </summary>
    public static unsafe long Generate(int handle, long seed, long first, int n, long pLabels, long pMeta, long pEps, long pLed)
    {
        var s = Samplers[handle];
        double* labels = (double*)pLabels, meta = (double*)pMeta;
        float* eps = (float*)pEps, led = (float*)pLed;
        int nl = s.Labels.Count, ne = 2 * s.GridEv.Length, nk = 2 * s.LedEv.Length;
        long draws = 0;
        Parallel.For(0, n, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2) }, i =>
        {
            var r = s.Sample((ulong)seed, first + i);
            for (int j = 0; j < nl; j++) labels[(long)i * nl + j] = r.Labels[j];
            meta[(long)i * 3] = r.WindowLo;
            meta[(long)i * 3 + 1] = r.WindowTop;
            meta[(long)i * 3 + 2] = r.Led ? 1 : 0;
            for (int j = 0; j < ne; j++) eps[(long)i * ne + j] = r.Eps[j];
            for (int j = 0; j < nk; j++) led[(long)i * nk + j] = r.LedEps[j];
            Interlocked.Add(ref draws, r.Attempts);
        });
        return draws;
    }

    /// <summary>ε₁ then ε₂ at <paramref name="nE"/> energies for n label rows (n × 2·nE float64), exactly as the app builds
    /// and evaluates the family's oscillator layer. Returns the number of rows that failed (NaN).</summary>
    public static unsafe int Eps(int handle, long pLabels, int n, long pEnergies, int nE, long pOut)
    {
        var s = Samplers[handle];
        double* labels = (double*)pLabels, energies = (double*)pEnergies, output = (double*)pOut;
        int nl = s.Labels.Count, failed = 0;
        var e = new double[nE];
        for (int j = 0; j < nE; j++) e[j] = energies[j];
        Parallel.For(0, n, i =>
        {
            var row = new double[nl];
            for (int j = 0; j < nl; j++) row[j] = labels[(long)i * nl + j];
            try
            {
                var pars = s.Build(row);
                for (int j = 0; j < nE; j++)
                {
                    var (e1, e2) = OscillatorSetSampler.Epsilon(pars, e[j]);
                    output[(long)i * 2 * nE + j] = e1;
                    output[(long)i * 2 * nE + nE + j] = e2;
                }
            }
            catch
            {
                Interlocked.Increment(ref failed);
                for (int j = 0; j < 2 * nE; j++) output[(long)i * 2 * nE + j] = double.NaN;
            }
        });
        return failed;
    }

    /// <summary>The network input (G × 4 float32) the app builds for one dielectric function given at nNodes ascending
    /// energies.</summary>
    public static unsafe void Features(int handle, long pNodeEv, long pEps1, long pEps2, int nNodes, long pOut)
    {
        var s = Samplers[handle];
        double[] Copy(long p)
        {
            var a = new double[nNodes];
            for (int j = 0; j < nNodes; j++) a[j] = ((double*)p)[j];
            return a;
        }
        var x = OscillatorNetInput.Build(s.GridEv, Copy(pNodeEv), Copy(pEps1), Copy(pEps2));
        for (int j = 0; j < x.Length; j++) ((float*)pOut)[j] = x[j];
    }
}
