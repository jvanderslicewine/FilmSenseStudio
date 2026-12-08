using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using FilmSense.Sdk;

namespace FilmSense.Native;

/// <summary>
/// The C interface of the FilmSense SDK (see include/filmsense.h for the reference). Conventions:
/// <list type="bullet">
/// <item>Objects are handles (int64): 0 means the call failed; <c>fs_last_error</c> says why. Free with
/// <c>fs_release</c>.</item>
/// <item>Functions returning int return 1 for success, 0 for failure (or a count / a length where documented).</item>
/// <item>Text is UTF-8. Text out: pass a buffer and its size; the return value is the full length, so call once with
/// size 0 to learn it.</item>
/// <item>Verbose: functions that take time accept a callback receiving one line at a time (NULL for none); the latest
/// line is also available from <c>fs_last_message</c> for polling from another thread (LabVIEW).</item>
/// </list>
/// </summary>
public static unsafe class Exports
{
    private static readonly ConcurrentDictionary<long, object> Handles = new();
    private static long _next;
    [ThreadStatic] private static string? _lastError;     // this thread's last call
    private static volatile string _lastFailure = "";       // the latest failure in any thread (LabVIEW may switch threads)
    private static volatile string _lastMessage = "";
    private static int _initialized;
    private static CancellationTokenSource _cancel = new();
    private static readonly ConcurrentDictionary<long, AlignmentReading> LastReading = new();

    /// <summary>Cancelled by fs_cancel: everything running stops.</summary>
    private static CancellationToken Cancel => Volatile.Read(ref _cancel).Token;

    // ---- plumbing -----------------------------------------------------------------------------------------------------

    private static long Add(object o)
    {
        long h = Interlocked.Increment(ref _next);
        Handles[h] = o;
        return h;
    }

    private static T Get<T>(long h) where T : class =>
        Handles.TryGetValue(h, out var o) && o is T t ? t : throw new ArgumentException($"Handle {h} is not a {typeof(T).Name} (released, or the wrong kind).");

    private static string Str(byte* p) => p == null ? "" : Marshal.PtrToStringUTF8((IntPtr)p) ?? "";

    private static int Out(string s, byte* buf, int len)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        if (buf != null && len > 0)
        {
            int n = Math.Min(bytes.Length, len - 1);
            while (n > 0 && n < bytes.Length && (bytes[n] & 0xC0) == 0x80) n--;   // never cut a character in half
            Marshal.Copy(bytes, 0, (IntPtr)buf, n);
            buf[n] = 0;
        }
        return bytes.Length;
    }

    private static int Copy(IReadOnlyList<double> src, double* dst, int len)
    {
        if (dst != null) for (int i = 0; i < Math.Min(src.Count, len); i++) dst[i] = src[i];
        return src.Count;
    }

    private static readonly string SdkVersion = FilmSenseSdk.ApiVersion.ToString(3);

    /// <summary>Runs an export that needs a license (licensing spec §8.1, §8.11): without one it fails with "FS SDK is not
    /// activated on this computer; run filmsense license activate." in fs_last_error. The process decides once (§8.12b),
    /// and its first such call starts the background check-in (§8.8).</summary>
    private static T Licensed<T>(Func<T> f, T failed) => Run(() =>
    {
        var process = FilmSense.Licensing.LicensingProcess.Get(SdkVersion);
        process.StartBackground();
        if (!process.Decide().Open) throw new InvalidOperationException(FilmSense.Licensing.Entitlements.SdkNotActivatedMessage);
        return f();
    }, failed);

    /// <summary>Runs an fs_license_* export, which works without a license: the first call of a process starts the
    /// background check-in, and each call sends pending deactivations in the background (spec §8.9 step 8).</summary>
    private static T LicenseCall<T>(Func<FilmSense.Licensing.LicensingProcess, T> f, T failed) => Run(() =>
    {
        var process = FilmSense.Licensing.LicensingProcess.Get(SdkVersion);
        process.StartBackground();
        process.SendPendingSoon();
        return f(process);
    }, failed);

    /// <summary>Runs an export: errors become fs_last_error, never a crash in the caller.</summary>
    private static T Run<T>(Func<T> f, T failed)
    {
        Init();
        try
        {
            _lastError = null;
            return f();
        }
        catch (Exception e)
        {
            _lastError = _lastFailure = Message(e);
            return failed;
        }
    }

    private static string Message(Exception e)
    {
        if (e is OperationCanceledException) return "Cancelled.";
        var inner = e;
        while (inner is AggregateException or TypeInitializationException or System.Reflection.TargetInvocationException
               && inner.InnerException != null)
            inner = inner.InnerException;
        if (inner is DllNotFoundException && inner.Message.Contains("onnxruntime", StringComparison.OrdinalIgnoreCase))
            return "The AI fit needs the network runtime (onnxruntime), which only the 64-bit libraries have (win-x64, win-arm64, macOS).";
        return inner is OperationCanceledException ? "Cancelled." : inner.Message;
    }

    private static Action<string>? Verbose(IntPtr callback)
    {
        var cb = (delegate* unmanaged[Cdecl]<byte*, void>)callback;
        return line =>
        {
            _lastMessage = line;
            if (callback == IntPtr.Zero) return;
            var bytes = Encoding.UTF8.GetBytes(line + "\0");
            fixed (byte* p = bytes) cb(p);
        };
    }

    private static readonly object InitGate = new();

    /// <summary>The library finds its material library and AI models in its own folder. Runs once; a call on another
    /// thread waits until it has finished. The AI files' key is installed first and unconditionally (it needs no
    /// folder), so the SDK's own key can never take its place.</summary>
    private static void Init()
    {
        if (Volatile.Read(ref _initialized) == 1) return;
        lock (InitGate)
        {
            if (_initialized == 1) return;
            FilmSenseStudio.Services.AssetFiles.Decrypt = AssetKey.Decrypt;   // the AI files ship encrypted with this library's key
            try
            {
                if (LibraryFolder() is { } dir)
                {
                    FilmSenseStudio.Services.AppPaths.ResourceFolder = dir;
                    // the AI's network runtime sits beside this library, not beside the program that loaded it
                    NativeLibrary.SetDllImportResolver(typeof(Microsoft.ML.OnnxRuntime.InferenceSession).Assembly, (name, _, _) =>
                    {
                        foreach (var file in new[] { name, name + ".dll", "lib" + name + ".dylib", "lib" + name + ".so" })
                            if (File.Exists(Path.Combine(dir, file)) && NativeLibrary.TryLoad(Path.Combine(dir, file), out var h)) return h;
                        return IntPtr.Zero;
                    });
                }
            }
            catch { /* keep the default folder */ }
            Volatile.Write(ref _initialized, 1);
        }
    }

    private static string? LibraryFolder()
    {
        IntPtr self = (IntPtr)(delegate* unmanaged[Cdecl]<byte*, int, int>)&Version;
        if (OperatingSystem.IsWindows())
        {
            if (!GetModuleHandleExW(0x4 | 0x2, self, out var module)) return null;   // FROM_ADDRESS | UNCHANGED_REFCOUNT
            var sb = new char[1024];
            fixed (char* p = sb)
            {
                int n = GetModuleFileNameW(module, p, sb.Length);
                return n > 0 ? Path.GetDirectoryName(new string(p, 0, n)) : null;
            }
        }
        DlInfo info;
        return dladdr(self, &info) != 0 && info.dli_fname != IntPtr.Zero ? Path.GetDirectoryName(Marshal.PtrToStringUTF8(info.dli_fname)) : null;
    }

    [DllImport("kernel32", SetLastError = true)] private static extern bool GetModuleHandleExW(int flags, IntPtr address, out IntPtr module);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern int GetModuleFileNameW(IntPtr module, char* name, int size);
    [StructLayout(LayoutKind.Sequential)] private struct DlInfo { public IntPtr dli_fname, dli_fbase, dli_sname, dli_saddr; }
    [DllImport("libdl")] private static extern int dladdr(IntPtr address, DlInfo* info);

    // ---- library ------------------------------------------------------------------------------------------------------

    [UnmanagedCallersOnly(EntryPoint = "fs_version", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int Version(byte* buf, int len) =>
        Run(() => Out($"FilmSense SDK {FilmSenseSdk.ApiVersion.ToString(3)} (engine {FilmSenseSdk.EngineVersion})", buf, len), 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_use_license", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int UseLicense(byte* pathOrText) => Run(() => { FilmSenseSdk.UseLicense(Str(pathOrText)); return 1; }, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_last_error", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int LastError(byte* buf, int len) => Out(_lastError ?? "", buf, len);

    [UnmanagedCallersOnly(EntryPoint = "fs_last_failure", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int LastFailure(byte* buf, int len) => Out(_lastFailure, buf, len);

    [UnmanagedCallersOnly(EntryPoint = "fs_cancel", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static void CancelAll()
    {
        var old = Interlocked.Exchange(ref _cancel, new CancellationTokenSource());
        old.Cancel();
    }

    [UnmanagedCallersOnly(EntryPoint = "fs_last_message", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int LastMessage(byte* buf, int len) => Out(_lastMessage, buf, len);

    [UnmanagedCallersOnly(EntryPoint = "fs_release", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static void Release(long handle)
    {
        if (Handles.TryRemove(handle, out var o) && o is Instrument i)
        {
            LastReading.TryRemove(handle, out _);
            try { i.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        }
    }

    // ---- licensing (licensing spec §8.11): these work without a license -------------------------------------------------

    [UnmanagedCallersOnly(EntryPoint = "fs_license_activate", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int LicenseActivate(byte* key, byte* label) => LicenseCall(_ =>
    {
        FilmSense.Sdk.Licensing.License.ActivateAsync(Str(key), label == null ? null : Str(label), Cancel).GetAwaiter().GetResult();
        return 1;
    }, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_license_checkin", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int LicenseCheckIn() => LicenseCall(process =>
    {
        var (outcome, _) = process.CheckInNowAsync(Cancel).GetAwaiter().GetResult();
        if (outcome.Contact) return 1;
        throw new InvalidOperationException(outcome.Message ?? outcome.Failure?.Text ?? (outcome.Run == FilmSense.Licensing.CheckInRun.NothingToCheck
            ? FilmSense.Licensing.LicensingTexts.NothingToCheck : "The check-in didn't reach Film Sense."));
    }, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_license_deactivate", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int LicenseDeactivate(byte* numberOrNull) => LicenseCall(process =>
    {
        var r = process.Client.DeactivateAsync(numberOrNull == null || *numberOrNull == 0 ? null : Str(numberOrNull), Cancel).GetAwaiter().GetResult();
        // what this returns and says is decided in FilmSense.Core (DeactivationResult.Native, where fslicense checks it), and
        // only passed on here: an error fails the call (Run puts it in fs_last_error and fs_last_failure), else the message
        var native = r.Native;
        if (native.Error is { } error) throw new InvalidOperationException(error);
        if (native.Message is { } message) _lastMessage = message;
        return native.Code;
    }, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_license_install", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int LicenseInstall(byte* pathOrText) => LicenseCall(_ =>
    {
        FilmSense.Sdk.Licensing.License.Install(Str(pathOrText));
        return 1;
    }, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_license_status_json", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int LicenseStatusJson(byte* buf, int len) => LicenseCall(process =>
        Out(FilmSense.Licensing.LicenseStatusReport.Json(process).ToString(Newtonsoft.Json.Formatting.Indented), buf, len), 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_shutdown", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static void Shutdown()
    {
        try { FilmSense.Licensing.LicensingProcess.Existing?.Shutdown(); }
        catch { /* never a crash in the caller */ }
    }

    // ---- measurements -------------------------------------------------------------------------------------------------

    [UnmanagedCallersOnly(EntryPoint = "fs_measurement_open", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static long MeasurementOpen(byte* path) => Licensed(() => Add(Measurement.Open(Str(path))), 0L);

    [UnmanagedCallersOnly(EntryPoint = "fs_measurement_simulate", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static long MeasurementSimulate(long model, byte* instrument, double angleDeg, double noise) => Licensed(() =>
    {
        var m = Measurement.Simulate(Get<FilmModel>(model), instrument == null ? "FS-8" : Str(instrument), angleDeg > 0 ? angleDeg : 65);
        return Add(noise > 0 ? m.WithNoise(noise) : m);
    }, 0L);

    [UnmanagedCallersOnly(EntryPoint = "fs_measurement_save", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int MeasurementSave(long m, byte* path) => Licensed(() => { Get<Measurement>(m).Save(Str(path)); return 1; }, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_measurement_angle_count", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int MeasurementAngleCount(long m) => Licensed(() => Get<Measurement>(m).AnglesOfIncidence.Count, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_measurement_angle", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static double MeasurementAngle(long m, int angleIndex) => Licensed(() => Get<Measurement>(m).AnglesOfIncidence[angleIndex], double.NaN);

    [UnmanagedCallersOnly(EntryPoint = "fs_measurement_data", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int MeasurementData(long m, int angleIndex, double* wavelengths, double* n, double* c, double* s, int len) => Licensed(() =>
    {
        var d = Get<Measurement>(m);
        var (nn, cc, ss) = d.Ncs(angleIndex);
        Copy(nn, n, len); Copy(cc, c, len); Copy(ss, s, len);
        return Copy(d.Wavelengths, wavelengths, len);
    }, 0);

    // ---- models -------------------------------------------------------------------------------------------------------

    [UnmanagedCallersOnly(EntryPoint = "fs_model_create", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static long ModelCreate(byte* substrate) => Licensed(() => Add(FilmModel.Create(substrate == null ? "Si" : Str(substrate))), 0L);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_prebuilt", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static long ModelPrebuilt(byte* name) => Licensed(() => Add(FilmModel.Prebuilt(Str(name))), 0L);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_load", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static long ModelLoad(byte* path) => Licensed(() => Add(FilmModel.Load(Str(path))), 0L);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_save", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int ModelSave(long model, byte* path) => Licensed(() => { Get<FilmModel>(model).Save(Str(path)); return 1; }, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_save_fs1", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int ModelSaveFs1(long model, byte* path) => Licensed(() => { Get<FilmModel>(model).SaveFs1(Str(path)); return 1; }, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_save_diagram", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int ModelSaveDiagram(long model, byte* svgPath) => Licensed(() => { Get<FilmModel>(model).SaveDiagram(Str(svgPath)); return 1; }, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_add_library_layer", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int ModelAddLibraryLayer(long model, byte* material, double thicknessNm, int fitThickness) => Licensed(() =>
        Get<FilmModel>(model).AddLayer(Material.Library(Str(material)), thicknessNm, fitThickness != 0).Number, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_add_cauchy_layer", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int ModelAddCauchyLayer(long model, double a, double b, double thicknessNm, int fit) => Licensed(() =>
        Get<FilmModel>(model).AddLayer(Material.Cauchy(a, b, fit: fit != 0), thicknessNm, fit != 0).Number, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_add_layer_json", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int ModelAddLayerJson(long model, byte* materialJson, double thicknessNm, int fitThickness) => Licensed(() =>
    {
        using var doc = JsonDocument.Parse(Str(materialJson));
        var e = doc.RootElement;
        // read before the layer is added, so a bad name leaves the model as it was (a material given as a string has none)
        string? name = e.ValueKind == JsonValueKind.Object && e.TryGetProperty("name", out var n)
            ? n.ValueKind switch
            {
                JsonValueKind.String => n.GetString(),
                JsonValueKind.Null => null,
                _ => throw new ArgumentException("\"name\" must be a string."),
            }
            : null;
        var layer = Get<FilmModel>(model).AddLayer(MaterialFrom(e), thicknessNm, fitThickness != 0);
        if (name != null) layer.Name = name;
        return layer.Number;
    }, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_add_roughness", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int ModelAddRoughness(long model, double thicknessNm, int fit) => Licensed(() => Get<FilmModel>(model).AddRoughness(thicknessNm, fit != 0).Number, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_remove_layer", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int ModelRemoveLayer(long model, int number) => Licensed(() => { Get<FilmModel>(model).RemoveLayer(number); return 1; }, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_clone", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static long ModelClone(long model) => Licensed(() => Add(Get<FilmModel>(model).Clone()), 0L);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_from_json", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static long ModelFromJson(byte* json) => Licensed(() => Add(FilmModel.FromJson(Str(json))), 0L);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_json", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int ModelJson(long model, byte* buf, int len) => Licensed(() => Out(Get<FilmModel>(model).ToJson(), buf, len), 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_layers_json", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int ModelLayersJson(long model, byte* buf, int len) => Licensed(() =>
    {
        var m = Get<FilmModel>(model);
        return Out(Json(w =>
        {
            w.WriteStartArray();
            void Layer(ModelLayer l)
            {
                w.WriteStartObject();
                w.WriteNumber("number", l.Number); w.WriteString("name", l.Name); w.WriteString("kind", l.Kind);
                w.WriteString("material", l.MaterialKind); Num(w, "thickness", l.Thickness); w.WriteBoolean("fitThickness", l.FitThickness);
                w.WriteString("color", l.Color);
                w.WriteEndObject();
            }
            foreach (var l in m.Layers.Reverse()) Layer(l);        // top first down to the substrate, as drawn
            foreach (var l in m.BacksideLayers) Layer(l);
            w.WriteEndArray();
        }), buf, len);
    }, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_layer_count", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int ModelLayerCount(long model) => Licensed(() => Get<FilmModel>(model).Layers.Count, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_set", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int ModelSet(long model, byte* key, double value) => Licensed(() => { Get<FilmModel>(model).SetParameter(Str(key), value); return 1; }, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_set_fit", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int ModelSetFit(long model, byte* key, int fit) => Licensed(() =>
    {
        var m = Get<FilmModel>(model);
        m.SetParameter(Str(key), m.Parameter(Str(key)).Value, fit != 0);
        return 1;
    }, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_get", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static double ModelGet(long model, byte* key) => Licensed(() => Get<FilmModel>(model).Parameter(Str(key)).Value, double.NaN);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_parameters_json", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int ModelParametersJson(long model, byte* buf, int len) => Licensed(() => Out(Json(w =>
    {
        w.WriteStartArray();
        foreach (var p in Get<FilmModel>(model).Parameters)
        {
            w.WriteStartObject();
            w.WriteString("key", p.Key); w.WriteString("name", p.Name); Num(w, "value", p.Value); w.WriteBoolean("fit", p.Fit);
            Num(w, "min", p.Min); Num(w, "max", p.Max); w.WriteString("unit", p.Unit);
            if (p.Layer is { } l) w.WriteNumber("layer", l); else w.WriteNull("layer");
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }), buf, len), 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_model_describe", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int ModelDescribe(long model, byte* buf, int len) => Licensed(() => Out(Get<FilmModel>(model).Describe(), buf, len), 0);

    // ---- fitting ------------------------------------------------------------------------------------------------------

    [UnmanagedCallersOnly(EntryPoint = "fs_rmse", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static double Rmse(long model, long measurement) => Licensed(() => Fitting.Rmse(Get<FilmModel>(model), Get<Measurement>(measurement)), double.NaN);

    [UnmanagedCallersOnly(EntryPoint = "fs_fit", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static long Fit(long model, long measurement, int maxIterations, IntPtr verbose) => Licensed(() =>
        Add(Fitting.Fit(Get<FilmModel>(model), Get<Measurement>(measurement), maxIterations > 0 ? maxIterations : 100, Verbose(verbose))), 0L);

    [UnmanagedCallersOnly(EntryPoint = "fs_fit_rmse", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static double FitRmse(long result) => Licensed(() => Get<FitResult>(result).Rmse, double.NaN);

    [UnmanagedCallersOnly(EntryPoint = "fs_fit_parameter_count", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int FitParameterCount(long result) => Licensed(() => Get<FitResult>(result).Parameters.Count, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_fit_parameter", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int FitParameter(long result, int index, byte* key, int keyLen, double* value, double* error) => Licensed(() =>
    {
        var p = Get<FitResult>(result).Parameters[index];
        if (value != null) *value = p.Value;
        if (error != null) *error = p.Error;
        return Out(p.Key, key, keyLen);
    }, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_fit_covariance", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int FitCovariance(long result, double* matrix, int len) => Licensed(() => Matrix(Get<FitResult>(result).Covariance, matrix, len), 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_fit_correlation", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int FitCorrelation(long result, double* matrix, int len) => Licensed(() => Matrix(Get<FitResult>(result).Correlation, matrix, len), 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_fit_json", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int FitJson(long result, byte* buf, int len) => Licensed(() =>
    {
        var r = Get<FitResult>(result);
        return Out(Json(w =>
        {
            w.WriteStartObject();
            Num(w, "rmse", r.Rmse); Num(w, "rmseBefore", r.RmseBefore); w.WriteNumber("iterations", r.Iterations);
            w.WriteString("stopReason", r.StopReason); w.WriteBoolean("converged", r.Converged);
            w.WriteNumber("points", r.Points); w.WriteNumber("degreesOfFreedom", r.DegreesOfFreedom);
            Num(w, "chiSquare", r.ChiSquare); Num(w, "reducedChiSquare", r.ReducedChiSquare); Num(w, "seconds", r.Duration.TotalSeconds);
            w.WriteStartArray("parameters");
            foreach (var p in r.Parameters)
            {
                w.WriteStartObject();
                w.WriteString("key", p.Key); Num(w, "value", p.Value); Num(w, "error", p.Error); Num(w, "start", p.StartValue);
                w.WriteString("unit", p.Unit); w.WriteBoolean("atLimit", p.AtLimit); Num(w, "sensitivity", p.Sensitivity);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            WriteMatrix(w, "covariance", r.Covariance);
            WriteMatrix(w, "correlation", r.Correlation);
            w.WriteEndObject();
        }), buf, len);
    }, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_smooth_curve", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int SmoothCurve(long model, long measurement, int angleIndex, double* wavelengths, double* n, double* c, double* s, int len) => Licensed(() =>
    {
        var curve = Fitting.CalculateSmooth(Get<FilmModel>(model), Get<Measurement>(measurement), angleIndex)
                    ?? throw new InvalidOperationException("The smooth curve could not be calculated.");
        Copy(curve.N, n, len); Copy(curve.C, c, len); Copy(curve.S, s, len);
        return Copy(curve.Wavelengths, wavelengths, len);
    }, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_fit_nk", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static long FitNk(long model, long measurement, int layer, IntPtr verbose) => Licensed(() =>
        Add(Fitting.FitNk(Get<FilmModel>(model), Get<Measurement>(measurement), layer, Verbose(verbose))), 0L);

    [UnmanagedCallersOnly(EntryPoint = "fs_nk_fit_rmse", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static double NkFitRmse(long result) => Licensed(() => Get<NkFitResult>(result).Rmse, double.NaN);

    [UnmanagedCallersOnly(EntryPoint = "fs_nk_fit_values", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int NkFitValues(long result, double* wavelengths, double* n, double* k, int len) => Licensed(() =>
    {
        var r = Get<NkFitResult>(result);
        Copy(r.N, n, len); Copy(r.K, k, len);
        return Copy(r.Wavelengths, wavelengths, len);
    }, 0);

    // ---- the AI fit ---------------------------------------------------------------------------------------------------

    [UnmanagedCallersOnly(EntryPoint = "fs_ai_fit", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static long AiFit(long measurement, byte* substrate, IntPtr verbose) => Licensed(() =>
        Add(AiFitting.Run(Get<Measurement>(measurement), substrate == null || *substrate == 0 ? AiFitting.AutoSubstrate : Str(substrate), Verbose(verbose), Cancel)), 0L);

    [UnmanagedCallersOnly(EntryPoint = "fs_ai_model", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static long AiModel(long aiResult) => Licensed(() => Add(Get<AiFitResult>(aiResult).Model.Clone()), 0L);

    [UnmanagedCallersOnly(EntryPoint = "fs_ai_json", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int AiJson(long aiResult, byte* buf, int len) => Licensed(() =>
    {
        var r = Get<AiFitResult>(aiResult);
        return Out(Json(w =>
        {
            // the final, fitted result only (nothing the AI computed on the way)
            w.WriteStartObject();
            w.WriteString("substrate", r.Substrate); w.WriteString("structure", r.Structure); w.WriteString("thickness", r.Thickness);
            Num(w, "rmse", r.Rmse); w.WriteBoolean("metalSubstrateSuspected", r.MetalSubstrateSuspected);
            w.WriteBoolean("underlayerSuspected", r.UnderlayerSuspected); Num(w, "indexChangeTopToBottom", r.IndexChangeTopToBottom);
            if (r.OtherPossibleSubstrate is { } other) w.WriteString("otherPossibleSubstrate", other); else w.WriteNull("otherPossibleSubstrate");
            w.WriteEndObject();
        }), buf, len);
    }, 0);

    // ---- instruments --------------------------------------------------------------------------------------------------

    [UnmanagedCallersOnly(EntryPoint = "fs_instrument_connect", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static long InstrumentConnect(byte* host) => Licensed(() => Add(Instrument.ConnectAsync(Str(host)).GetAwaiter().GetResult()), 0L);

    [UnmanagedCallersOnly(EntryPoint = "fs_instrument_connect_simulated", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static long InstrumentConnectSimulated(long sampleModel) => Licensed(() =>
        Add(Instrument.ConnectSimulatedAsync(sampleModel == 0 ? null : Get<FilmModel>(sampleModel)).GetAwaiter().GetResult()), 0L);

    [UnmanagedCallersOnly(EntryPoint = "fs_instrument_info_json", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int InstrumentInfoJson(long instrument, byte* buf, int len) => Licensed(() =>
    {
        var i = Get<Instrument>(instrument).Info;
        return Out(Json(w =>
        {
            w.WriteStartObject();
            w.WriteString("model", i.Model); w.WriteString("serialNumber", i.SerialNumber); w.WriteString("firmware", i.Firmware);
            w.WriteNumber("leds", i.Leds); Num(w, "nominalAngle", i.NominalAngle); w.WriteBoolean("canAlign", i.CanAlign);
            w.WriteBoolean("canCalibrate", i.CanCalibrate); w.WriteBoolean("simulated", i.IsSimulated);
            w.WriteEndObject();
        }), buf, len);
    }, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_instrument_measure", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static long InstrumentMeasure(long instrument, double acquisitionSeconds) => Licensed(() =>
        Add(Get<Instrument>(instrument).MeasureAsync(acquisitionSeconds, Cancel).GetAwaiter().GetResult()), 0L);

    [UnmanagedCallersOnly(EntryPoint = "fs_instrument_align", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int InstrumentAlign(long instrument, double timeoutSeconds, IntPtr onReading) => Licensed(() =>
    {
        var cb = (delegate* unmanaged[Cdecl]<double, double, double, int, void>)onReading;
        LastReading.TryRemove(instrument, out _);   // a poller sees this run's readings only
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds > 0 ? timeoutSeconds : 120));
        var token = Cancel;
        try
        {
            Get<Instrument>(instrument).AlignAsync(r =>
            {
                LastReading[instrument] = r;
                _lastMessage = $"Align: X {r.X:+0.000;-0.000}  Y {r.Y:+0.000;-0.000}  signal {r.Intensity:0.0}  {r.Advice}";
                if (onReading != IntPtr.Zero) cb(r.X, r.Y, r.Intensity, r.IsAligned ? 1 : 0);
            }, cancellationToken: cts.Token).GetAwaiter().GetResult();
            return 1;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Not aligned within the time allowed.");
        }
    }, 0);

    [UnmanagedCallersOnly(EntryPoint = "fs_instrument_alignment", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int InstrumentAlignment(long instrument, double* x, double* y, double* signal) => Licensed(() =>
    {
        Get<Instrument>(instrument);
        // no reading yet isn't a failure: a poller in a parallel loop mustn't overwrite fs_last_failure
        if (!LastReading.TryGetValue(instrument, out var r)) return -1;
        if (x != null) *x = r.X;
        if (y != null) *y = r.Y;
        if (signal != null) *signal = r.Intensity;
        return r.IsAligned ? 1 : 0;
    }, -1);

    [UnmanagedCallersOnly(EntryPoint = "fs_instrument_calibrate", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static int InstrumentCalibrate(long instrument, IntPtr confirm, IntPtr verbose, byte* resultJson, int len)
    {
        CalibrationResult? result = null;
        int ok = Licensed(() =>
        {
            LastReading.TryRemove(instrument, out _);   // a poller sees this run's readings only
            result = Get<Instrument>(instrument).CalibrateAsync(new Guide(instrument, confirm, Verbose(verbose)!), Cancel).GetAwaiter().GetResult();
            if (!result.Succeeded) throw new InvalidOperationException(result.Message);
            return 1;
        }, 0);
        // result_json is written whatever happened. A call that ended without the calibration's outcome (no license, not
        // connected, busy, connection lost) gets its error as the message and "error": true, so a wrapper can raise it; a
        // cancel is an outcome, "cancelled" (Message words every cancel "Cancelled.")
        var r = result ?? new CalibrationResult(false, _lastError == "Cancelled.", _lastError ?? "");
        bool error = result == null && !r.Cancelled;
        try
        {
            Out(Json(w =>
            {
                w.WriteStartObject();
                w.WriteBoolean("succeeded", r.Succeeded); w.WriteBoolean("cancelled", r.Cancelled); w.WriteString("message", r.Message);
                if (r.Rmse is { } x) Num(w, "rmse", x); if (r.OffSampleRmse is { } y) Num(w, "offSampleRmse", y);
                w.WriteString("report", r.Report);
                w.WriteBoolean("error", error);
                w.WriteEndObject();
            }), resultJson, len);
        }
        catch { /* never a crash in the caller */ }
        return ok;
    }

    /// <summary>The calibration's prompts through C callbacks: confirm(title, message) returns 1 to go on (NULL: go on,
    /// the caller has prompted already); alignment and progress go to the verbose lines.</summary>
    private sealed class Guide(long instrument, IntPtr confirm, Action<string> say) : ICalibrationGuide
    {
        public Task<bool> ConfirmAsync(string title, string message, CancellationToken cancellationToken)
        {
            say($"{title}: {message}");
            if (confirm == IntPtr.Zero) return Task.FromResult(true);
            var cb = (delegate* unmanaged[Cdecl]<byte*, byte*, int>)confirm;
            var t = Encoding.UTF8.GetBytes(title + "\0");
            var m = Encoding.UTF8.GetBytes(message + "\0");
            fixed (byte* pt = t, pm = m) return Task.FromResult(cb(pt, pm) != 0);
        }

        public void ShowAlignment(AlignmentReading r)
        {
            LastReading[instrument] = r;
            say($"Align: X {r.X:+0.000;-0.000}  Y {r.Y:+0.000;-0.000}  signal {r.Intensity:0.0}  {r.Advice}");
        }

        public void ShowProgress(CalibrationProgress p) => say($"Calibrating {p.Fraction:P0}: {p.Text}");
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------

    private static Material MaterialFrom(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.String) return e.GetString()!.Equals("void", StringComparison.OrdinalIgnoreCase) ? Material.Void : Material.Library(e.GetString()!);
        double D(string name, double def) => e.TryGetProperty(name, out var v) && v.TryGetDouble(out var d) ? d : def;
        string S(string name) => e.TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";
        Oscillator Osc(JsonElement o)
        {
            double O(string n, double def) => o.TryGetProperty(n, out var v) && v.TryGetDouble(out var d) ? d : def;
            string type = o.TryGetProperty("type", out var t) ? (t.GetString() ?? "").ToLowerInvariant() : "tauclorentz";
            return type switch
            {
                "gaussian" => Oscillator.Gaussian(O("amp", 1), O("en", 4), O("br", 0.5)),
                "lorentz" => Oscillator.Lorentz(O("amp", 1), O("en", 4), O("br", 0.5)),
                "drude" => Oscillator.Drude(O("ep", 9), O("br", 0.1)),
                _ => Oscillator.TaucLorentz(O("amp", 100), O("en", 3.5), O("br", 1), O("eg", 1.1)),
            };
        }
        string kind = S("kind").ToLowerInvariant().Replace("-", "").Replace(" ", "");
        return kind switch
        {
            "library" => Material.Library(S("material") is { Length: > 0 } lib ? lib : S("name")),
            "file" => Material.FromFile(S("path")),
            "cauchy" => Material.Cauchy(D("a", 1.46), D("b", 0.003), D("c", 0), D("kAmp", 0)),
            "cauchyfs" => Material.CauchyFs(D("n633", 1.45), D("nSlope", 0.01), D("k633", 0)),
            "tauclorentz" or "gaussian" or "lorentz" or "drude" => Material.Oscillators(D("einf", 1), Osc(Merge(e, kind))),
            "oscillators" => Material.Oscillators(D("einf", 1), e.TryGetProperty("oscillators", out var list) ? list.EnumerateArray().Select(Osc).ToArray() : Array.Empty<Oscillator>()),
            "ema" => Material.Ema(MaterialFrom(e.GetProperty("material1")), e.TryGetProperty("material2", out var m2) ? MaterialFrom(m2) : Material.Void, D("percent2", 20)),
            "void" => Material.Void,
            _ => throw new ArgumentException($"Unknown material kind \"{kind}\": use library, file, cauchy, cauchyfs, tauclorentz, gaussian, lorentz, drude, oscillators, ema or void."),
        };
    }

    /// <summary>The material object itself, with its "type" set to the oscillator kind.</summary>
    private static JsonElement Merge(JsonElement e, string type)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            foreach (var p in e.EnumerateObject()) if (p.Name != "type") p.WriteTo(w);
            w.WriteString("type", type);
            w.WriteEndObject();
        }
        return JsonDocument.Parse(ms.ToArray()).RootElement.Clone();
    }

    private static string Json(Action<Utf8JsonWriter> write)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true })) write(w);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void Num(Utf8JsonWriter w, string name, double v)
    {
        if (double.IsFinite(v)) w.WriteNumber(name, v); else w.WriteNull(name);
    }

    private static void WriteMatrix(Utf8JsonWriter w, string name, double[,]? m)
    {
        if (m == null) { w.WriteNull(name); return; }
        w.WriteStartArray(name);
        for (int i = 0; i < m.GetLength(0); i++)
        {
            w.WriteStartArray();
            for (int j = 0; j < m.GetLength(1); j++) { if (double.IsFinite(m[i, j])) w.WriteNumberValue(m[i, j]); else w.WriteNullValue(); }
            w.WriteEndArray();
        }
        w.WriteEndArray();
    }

    /// <summary>An m×m matrix, row by row (row-major) into <paramref name="dst"/>; returns m.</summary>
    private static int Matrix(double[,]? m, double* dst, int len)
    {
        if (m == null) throw new InvalidOperationException("Not available for this fit.");
        int n = m.GetLength(0);
        if (dst != null) for (int i = 0; i < n; i++) for (int j = 0; j < n && i * n + j < len; j++) dst[i * n + j] = m[i, j];
        return n;
    }
}
