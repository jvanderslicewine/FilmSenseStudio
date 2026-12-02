using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Optimization;
using Newtonsoft.Json;
using Parquet;
using Parquet.Schema;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// Bulk training-set generation (right-click Generate → Parquet):
/// Latin-hypercube samples every Fit-enabled parameter within its Min/Max bounds, runs the
/// forward model for each sample, and writes one column-oriented Parquet file. The spectra
/// come from the app's own physics (Optimize.ComputeModel, LED lineshapes honored), so a
/// network trained on this file needs no cross-engine parity checks.
/// Columns: one per varying parameter (its collector name), then N_/C_/S_{angle}_{wavelength}
/// per channel point. File-level metadata key "fs_training_meta" holds wavelengths, angles,
/// parameter names and bounds as JSON.
/// </summary>
internal static class TrainingSetGenerator
{
    /// <summary>
    /// The workers leave two cores to the rest of the app: with every core busy the thread pool had no thread for the
    /// instrument's replies, so its commands timed out (5 s) and the connection dropped and reconnected over and over.
    /// </summary>
    private static ParallelOptions WorkerOptions(CancellationToken ct) => new()
    {
        CancellationToken = ct,
        MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2),
    };

    /// <summary>The LED convolution of every training file: the FS-1's own (the app default, and what the trainer's
    /// physics engine uses), whatever the Options setting -- Sparse's few points per LED miss a thick film's fringes.</summary>
    private const LedQuadratureDensity Quadrature = LedQuadratureDensity.FilmSense;

    /// <summary>Stratified Latin-hypercube sample: n rows over the given bounds.</summary>
    public static double[][] LatinHypercube(int n, IReadOnlyList<(double Lo, double Hi)> bounds, Random rng)
    {
        int d = bounds.Count;
        var rows = new double[n][];
        for (int i = 0; i < n; i++) rows[i] = new double[d];

        var perm = new int[n];
        for (int j = 0; j < d; j++)
        {
            for (int i = 0; i < n; i++) perm[i] = i;
            for (int i = n - 1; i > 0; i--)   // Fisher-Yates
            {
                int k = rng.Next(i + 1);
                (perm[i], perm[k]) = (perm[k], perm[i]);
            }
            (double lo, double hi) = bounds[j];
            for (int i = 0; i < n; i++)
                rows[i][j] = lo + (perm[i] + rng.NextDouble()) / n * (hi - lo);
        }
        return rows;
    }

    /// <summary>The parameters a generation run will vary: Fit-enabled with a real Min&lt;Max span.</summary>
    public static List<FitParameter> VaryingParameters(ModelObject model) =>
        Optimize.CollectAllParamsForModel(model).Values
            .Where(p => p.Fit && double.IsFinite(p.Min) && double.IsFinite(p.Max) && p.Max > p.Min)
            .ToList();

    /// <summary>
    /// Generates <paramref name="count"/> LHS samples and writes the Parquet file.
    /// Runs on a snapshot clone per worker thread; the passed model is never mutated.
    /// Returns the number of rows with fully finite spectra.
    /// </summary>
    public static async Task<int> GenerateParquetAsync(
        ModelObject model, double[] wavelengths, List<double> angles, List<LedLineshape> lineshapes,
        int count, int seed, string outputPath,
        IProgress<double> progress = null, CancellationToken ct = default)
    {
        if (model == null || model.Layers.Count == 0)
            throw new InvalidOperationException("Build a model first.");
        if (wavelengths == null || wavelengths.Length == 0 || angles == null || angles.Count == 0)
            throw new ArgumentException("Need at least one wavelength and one angle.");

        var snapshot = model.DeepClone<ModelObject>();
        // LED convolution is gated on the model flag; when the caller supplies lineshapes the
        // intent is LED-realistic data, so force it — a silently unconvolved FS-8 training set
        // would mismatch any physics loss built on the LED quadrature.
        if (lineshapes != null && lineshapes.Count == wavelengths.Length)
            snapshot.LedCorrectionEnabled = true;
        var varying = VaryingParameters(snapshot);
        if (varying.Count == 0)
            throw new InvalidOperationException(
                "No parameters to vary: enable Fit on the parameters to sample and set their Min/Max bounds.");

        string[] paramNames = varying.Select(p => p.Name).ToArray();
        var bounds = varying.Select(p => (p.Min, p.Max)).ToList();
        var lhs = LatinHypercube(count, bounds, new Random(seed));

        int nWl = wavelengths.Length;
        int nAng = angles.Count;
        // column buffers: params first, then N/C/S per (angle, wavelength)
        var paramCols = new double[varying.Count][];
        for (int j = 0; j < varying.Count; j++) paramCols[j] = new double[count];
        var specCols = new double[nAng * nWl * 3][];
        for (int c = 0; c < specCols.Length; c++) specCols[c] = new double[count];

        int done = 0, finiteRows = 0;

        await Task.Run(() =>
        {
            var po = WorkerOptions(ct);
            Parallel.For(0, count, po,
                () =>
                {
                    var clone = snapshot.DeepClone<ModelObject>();
                    var map = Optimize.CollectAllParamsForModel(clone);
                    var data = new EllipsometryData
                    {
                        Wavelengths = wavelengths,
                        AnglesOfIncidence = new List<double>(angles),
                        SelectedAngles = new List<double>(angles),
                        LedLineshapes = lineshapes,
                    };
                    return (clone, map, data);
                },
                (i, _, local) =>
                {
                    for (int j = 0; j < paramNames.Length; j++)
                    {
                        if (local.map.TryGetValue(paramNames[j], out var fp))
                            fp.Value = lhs[i][j];
                        paramCols[j][i] = lhs[i][j];
                    }

                    var calc = new Optimize(local.data, local.clone, maxIter: 1, ledQuadrature: Quadrature).ComputeModel();
                    bool finite = true;
                    for (int a = 0; a < nAng; a++)
                    {
                        var (_, _, nArr, cArr, sArr, _) = calc[angles[a]];
                        int baseIdx = a * nWl * 3;
                        for (int w = 0; w < nWl; w++)
                        {
                            double nv = nArr[w], cv = cArr[w], sv = sArr[w];
                            specCols[baseIdx + w][i] = nv;
                            specCols[baseIdx + nWl + w][i] = cv;
                            specCols[baseIdx + 2 * nWl + w][i] = sv;
                            finite &= double.IsFinite(nv) && double.IsFinite(cv) && double.IsFinite(sv);
                        }
                    }
                    if (finite) Interlocked.Increment(ref finiteRows);

                    int d = Interlocked.Increment(ref done);
                    if (progress != null && (d % 1000 == 0 || d == count))
                        progress.Report((double)d / count);
                    return local;
                },
                _ => { });
        }, ct);

        // schema: params, then N/C/S per angle block (angle label only when multi-angle)
        var fields = new List<DataField>();
        foreach (var nm in paramNames)
            fields.Add(new DataField<double>(nm));
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var specNames = new List<string>();
        foreach (double a in angles)
        {
            string suffix = nAng > 1 ? "_" + a.ToString("0.##", inv) : "";
            foreach (string ch in new[] { "N", "C", "S" })
                foreach (double w in wavelengths)
                    specNames.Add($"{ch}{suffix}_{w.ToString("0.##", inv)}");
        }
        foreach (var nm in specNames)
            fields.Add(new DataField<double>(nm));
        var schema = new ParquetSchema(fields.Cast<Field>().ToArray());

        string meta = JsonConvert.SerializeObject(new
        {
            generator = "FS Studio TrainingSetGenerator",
            count,
            seed,
            wavelengths,
            angles,
            ledQuadrature = Quadrature.ToString(),
            parameters = paramNames,
            bounds = bounds.Select(b => new[] { b.Item1, b.Item2 }).ToArray(),
        });

        using var fs = File.Create(outputPath);
        await using (var writer = await ParquetWriter.CreateAsync(schema, fs, cancellationToken: ct))
        {
            writer.CustomMetadata = new Dictionary<string, string> { ["fs_training_meta"] = meta };

            const int RowGroup = 100_000;
            for (int start = 0; start < count; start += RowGroup)
            {
                int len = Math.Min(RowGroup, count - start);
                using var rg = writer.CreateRowGroup();
                int f = 0;
                foreach (var col in paramCols)
                    await rg.WriteAsync(fields[f++], new ReadOnlyMemory<double>(col, start, len), null, null, ct);
                foreach (var col in specCols)
                    await rg.WriteAsync(fields[f++], new ReadOnlyMemory<double>(col, start, len), null, null, ct);
            }
        }

        return finiteRows;
    }

    /// <summary>
    /// Recipe generation (Assets\ML\fs8_training_recipes.json): <paramref name="count"/> physically valid rows of one
    /// recipe class on one substrate. Rows come from Latin-hypercube batches through <see cref="TrainingRecipeSampler"/>
    /// (reparameterized, unphysical ones rejected and refilled), each with its own structure (native oxide, grading,
    /// roughness, non-uniformity, backside as the nuisances fall). Columns: the class's labels, "opaque" (1 = light never
    /// reaches the substrate: the trainer masks the thickness), nuis_* columns, then N_/C_/S_/D_{wavelength} per angle
    /// (D = depolarization). Accepted rows are appended in batch order, so a seed gives the same file.
    /// Returns the number of rows written (= count unless cancelled).
    /// </summary>
    public static async Task<int> GenerateRecipeParquetAsync(
        TrainingRecipe recipe, string className, string substrate,
        double[] wavelengths, List<double> angles, List<LedLineshape> lineshapes,
        int count, int seed, string outputPath,
        IProgress<double> progress = null, CancellationToken ct = default)
    {
        if (wavelengths == null || wavelengths.Length == 0 || angles == null || angles.Count == 0)
            throw new ArgumentException("Need at least one wavelength and one angle.");
        if (!Services.Fs8V2InferenceService.SubstrateMaterial.TryGetValue(substrate, out var subFile))
            throw new ArgumentException($"Unknown substrate '{substrate}'.");

        string layers = Path.Combine(FilmSenseStudio.Services.AppPaths.ResourceFolder, "layers");
        var (subMat, subLabel) = TrainingRecipe.LoadLibraryFile(layers, subFile);
        var substrateLayer = LayerFactory.CreateSubstrate(subMat, subLabel ?? substrate);
        var (oxide, _) = TrainingRecipe.LoadLibraryFile(layers, Services.Fs8V2InferenceService.SubstrateMaterial["sio2"]);
        bool led = lineshapes != null && lineshapes.Count == wavelengths.Length;

        // a recipe class, or a two-layer stack (recipe "stacks": Si only)
        bool isStack = recipe.Stacks != null && recipe.Stacks.ContainsKey(className);
        IRecipeSampler NewSampler() => isStack
            ? new TrainingStackSampler(recipe, className, substrate, wavelengths, substrateLayer, oxide, layers)
            : new TrainingRecipeSampler(recipe, className, substrate, wavelengths, substrateLayer, oxide);
        var probe = NewSampler();
        var labelNames = probe.LabelNames.ToArray();
        var nuisNames = probe.NuisanceNames.ToArray();
        var flagNames = probe.FlagNames.ToArray();

        int nWl = wavelengths.Length, nAng = angles.Count;
        int nSpec = nAng * nWl * 4;
        var labelCols = labelNames.Select(_ => new double[count]).ToArray();
        var nuisCols = nuisNames.Select(_ => new double[count]).ToArray();
        var flagCols = flagNames.Select(_ => new double[count]).ToArray();
        var specCols = Enumerable.Range(0, nSpec).Select(_ => new double[count]).ToArray();

        var rng = new Random(seed);
        var unitBounds = Enumerable.Repeat((0.0, 1.0), TrainingRecipeSampler.Dims).ToList();
        int filled = 0, tried = 0;
        // Batches of about 1/50 of the run (1k–20k rows), so the progress moves steadily even for small runs.
        int Batch = Math.Clamp(count / 50, 1_000, 20_000);

        await Task.Run(() =>
        {
            while (filled < count)
            {
                ct.ThrowIfCancellationRequested();
                if (tried > 50L * count + 1_000_000)
                    throw new InvalidOperationException($"The '{className}' recipe rejects almost every sample: check its ranges and constraints.");
                var unit = LatinHypercube(Batch, unitBounds, rng);
                tried += Batch;
                var rows = new (RecipeRow Row, double[] Spec)[Batch];

                Parallel.For(0, Batch, WorkerOptions(ct),
                    NewSampler,
                    (i, _, sampler) =>
                    {
                        var row = sampler.Sample(unit[i]);
                        if (row == null) return sampler;
                        row.Model.LedCorrectionEnabled = led;
                        var data = new EllipsometryData
                        {
                            Wavelengths = wavelengths,
                            AnglesOfIncidence = new List<double>(angles),
                            SelectedAngles = new List<double>(angles),
                            LedLineshapes = lineshapes,
                        };
                        var calc = new Optimize(data, row.Model, maxIter: 1, ledQuadrature: Quadrature).ComputeModel();
                        var spec = new double[nSpec];
                        for (int a = 0; a < nAng; a++)
                        {
                            var (_, _, nArr, cArr, sArr, dArr) = calc[angles[a]];
                            int o = a * nWl * 4;
                            for (int w = 0; w < nWl; w++)
                            {
                                spec[o + w] = nArr[w];
                                spec[o + nWl + w] = cArr[w];
                                spec[o + 2 * nWl + w] = sArr[w];
                                spec[o + 3 * nWl + w] = dArr[w];
                            }
                        }
                        if (spec.All(double.IsFinite)) rows[i] = (row, spec);
                        return sampler;
                    },
                    _ => { });

                // Append the accepted rows in batch order (deterministic for a seed).
                foreach (var (row, spec) in rows)
                {
                    if (row == null || filled >= count) continue;
                    for (int j = 0; j < labelNames.Length; j++)
                        labelCols[j][filled] = row.Labels.TryGetValue(labelNames[j], out var v) ? v : double.NaN;
                    for (int j = 0; j < nuisNames.Length; j++)
                        nuisCols[j][filled] = row.Nuisance.TryGetValue(nuisNames[j], out var v) ? v : 0.0;
                    for (int j = 0; j < flagNames.Length; j++)
                        flagCols[j][filled] = row.Flags.TryGetValue(flagNames[j], out var fv) ? fv : 0.0;
                    for (int c = 0; c < nSpec; c++) specCols[c][filled] = spec[c];
                    filled++;
                }
                progress?.Report((double)filled / count);
            }
        }, ct);

        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var names = new List<string>(labelNames);
        names.AddRange(flagNames);
        names.AddRange(nuisNames.Select(n => "nuis_" + n));
        foreach (double a in angles)
        {
            string suffix = nAng > 1 ? "_" + a.ToString("0.##", inv) : "";
            foreach (string ch in new[] { "N", "C", "S", "D" })
                foreach (double w in wavelengths)
                    names.Add($"{ch}{suffix}_{w.ToString("0.##", inv)}");
        }
        var fields = names.Select(n => new DataField<double>(n)).ToArray();
        var schema = new ParquetSchema(fields.Cast<Field>().ToArray());

        string meta = JsonConvert.SerializeObject(new
        {
            generator = "FS Studio TrainingSetGenerator (recipe)",
            recipeVersion = recipe.Version,
            @class = className,
            kind = isStack ? "stack" : "class",
            stack = isStack ? recipe.Stacks[className] : null,
            flags = flagNames,
            substrate,
            count,
            seed,
            accepted = filled,
            tried,
            wavelengths,
            angles,
            ledQuadrature = Quadrature.ToString(),
            labels = labelNames,
            nuisances = nuisNames,
            fixedNuisances = probe.FixedNuisances,
            bounds = probe.LabelBounds.ToDictionary(kv => kv.Key, kv => new { lo = kv.Value.Lo, hi = kv.Value.Hi, dist = kv.Value.Dist }),
            thickness = isStack ? null : recipe.Classes[className].Thickness ?? recipe.Thickness,
        });

        using var fs = File.Create(outputPath);
        await using (var writer = await ParquetWriter.CreateAsync(schema, fs, cancellationToken: ct))
        {
            writer.CustomMetadata = new Dictionary<string, string> { ["fs_training_meta"] = meta };
            var cols = labelCols.Concat(flagCols).Concat(nuisCols).Concat(specCols).ToArray();
            const int RowGroup = 100_000;
            for (int start = 0; start < filled; start += RowGroup)
            {
                int len = Math.Min(RowGroup, filled - start);
                using var rg = writer.CreateRowGroup();
                for (int f = 0; f < cols.Length; f++)
                    await rg.WriteAsync(fields[f], new ReadOnlyMemory<double>(cols[f], start, len), null, null, ct);
            }
        }
        return filled;
    }
}
