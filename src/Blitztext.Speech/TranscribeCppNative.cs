using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Blitztext.Speech;

// NEIF-Anpassung: the C API of transcribe.cpp (https://github.com/handy-computer/transcribe.cpp,
// MIT), version 0.5.2, for Qwen3-ASR. The library and its ggml modules live in their own folder
// (runtimes/transcribe-cpp/win-x64), apart from the ggml of Whisper.net. They are loaded by full
// path, so Windows finds ggml.dll and ggml-base.dll next to transcribe.dll and never in the app
// folder. Before 1.0 the struct layouts may change between releases, so the version and every
// struct size are checked against the loaded library before the first call that takes a struct.

/// <summary>NEIF-Anpassung: raw entry points of transcribe.dll, loaded once per process.</summary>
internal static unsafe class TranscribeCppNative
{
    public const string ExpectedVersion = "0.5.2";
    public const string RuntimeFolder = "runtimes/transcribe-cpp/win-x64";

    public const int StatusOk = 0;
    public const int StatusBackendError = 8;

    public const int BackendCpu = 1;
    public const int BackendVulkan = 3;
    public const uint BackendMaskAll = 0xFFFFFFFFu;

    public const int FeatureVocabulary = 7;
    public const int FeatureContextPrompt = 8;

    private const int LogLevelWarn = 2;
    private const int LogLevelError = 3;
    private const int LogLevelContinue = 5;

    private const int AbiModelLoadParams = 0;
    private const int AbiSessionParams = 1;
    private const int AbiRunParams = 2;
    private const int AbiDeviceInfo = 13;
    private const int AbiBackendInitParams = 15;

    [StructLayout(LayoutKind.Sequential)]
    public struct BackendInitParams
    {
        public ulong StructSize;
        public IntPtr ArtifactDir;
        public uint AllowedBackends;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ModelLoadParams
    {
        public ulong StructSize;
        public int Backend;
        public IntPtr Device;
        public byte NoMmap;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SessionParams
    {
        public ulong StructSize;
        public int Threads;
        public int KvType;
        public int ContextTokens;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RunParams
    {
        public ulong StructSize;
        public int Task;
        public int Timestamps;
        public int Pnc;
        public int Itn;
        public int Diarize;
        public IntPtr Language;
        public IntPtr TargetLanguage;
        public byte KeepSpecialTags;
        public IntPtr Family;
        public int SpecKDrafts;
        public IntPtr Vocabulary;
        public int VocabularyCount;
        public IntPtr Prompt;
        public IntPtr Prefix;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceInfo
    {
        public ulong StructSize;
        public IntPtr Name;
        public IntPtr Description;
        public IntPtr Kind;
        public IntPtr DeviceId;
        public ulong MemoryTotal;
        public ulong MemoryFree;
        public int DeviceType;
        public IntPtr DeviceUuid;
    }

    private static readonly object InitLock = new();
    private static bool _loaded;
    private static int _backendStatus = -1;
    private static readonly List<string> StartupLines = [];
    private static volatile bool _collectStartupLines = true;
    private static volatile Action<string>? _log;

    // Function pointers, filled by Load.
    private static delegate* unmanaged[Cdecl]<IntPtr> _version;
    private static delegate* unmanaged[Cdecl]<int, IntPtr> _statusString;
    private static delegate* unmanaged[Cdecl]<int, nuint> _abiStructSize;
    private static delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, IntPtr, IntPtr, void>, IntPtr, void> _logSet;
    private static delegate* unmanaged[Cdecl]<BackendInitParams*, void> _backendInitParamsInit;
    private static delegate* unmanaged[Cdecl]<BackendInitParams*, int> _initBackendsEx;
    private static delegate* unmanaged[Cdecl]<int, byte> _backendAvailable;
    private static delegate* unmanaged[Cdecl]<ModelLoadParams*, void> _modelLoadParamsInit;
    private static delegate* unmanaged[Cdecl]<IntPtr, ModelLoadParams*, IntPtr*, int> _modelLoadFile;
    private static delegate* unmanaged[Cdecl]<IntPtr, void> _modelFree;
    private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr> _modelBackend;
    private static delegate* unmanaged[Cdecl]<IntPtr, int, byte> _modelSupports;
    private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr> _modelDevice;
    private static delegate* unmanaged[Cdecl]<DeviceInfo*, void> _deviceInfoInit;
    private static delegate* unmanaged[Cdecl]<IntPtr, DeviceInfo*, int> _deviceGetInfo;
    private static delegate* unmanaged[Cdecl]<SessionParams*, void> _sessionParamsInit;
    private static delegate* unmanaged[Cdecl]<IntPtr, SessionParams*, IntPtr*, int> _sessionInit;
    private static delegate* unmanaged[Cdecl]<IntPtr, void> _sessionFree;
    private static delegate* unmanaged[Cdecl]<RunParams*, void> _runParamsInit;
    private static delegate* unmanaged[Cdecl]<IntPtr, float*, int, RunParams*, int> _run;
    private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr> _fullText;

    /// <summary>The folder with transcribe.dll and its ggml modules, next to the app.</summary>
    public static string RuntimeDirectory => Path.Combine(AppContext.BaseDirectory, RuntimeFolder.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>
    /// Loads the library and registers its compute backends (CPU and, with a working driver,
    /// Vulkan) once per process. Throws with a readable message when the library is missing, has
    /// another version or a different struct layout, or when no backend at all could start.
    /// </summary>
    public static void EnsureLoaded(Action<string>? log)
    {
        lock (InitLock)
        {
            if (!_loaded)
            {
                Load();
                _loaded = true;
            }
            if (_backendStatus < 0)
            {
                InitBackends(log);
                _log = log;
            }
            if (_backendStatus != StatusOk)
            {
                throw new InvalidOperationException(
                    $"transcribe.cpp hat kein Rechenwerk gefunden ({StatusText(_backendStatus)}).");
            }
        }
    }

    private static void Load()
    {
        var path = Path.Combine(RuntimeDirectory, "transcribe.dll");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"transcribe.cpp fehlt: {path}", path);
        }
        // A full path makes Windows look for ggml.dll and ggml-base.dll in the folder of
        // transcribe.dll first, so they never mix with other copies of ggml.
        var handle = NativeLibrary.Load(path);

        _version = (delegate* unmanaged[Cdecl]<IntPtr>)Export(handle, "transcribe_version");
        var version = Marshal.PtrToStringUTF8(_version()) ?? "";
        if (version != ExpectedVersion)
        {
            throw new InvalidOperationException(
                $"transcribe.cpp hat die Version {version}, Blitztext erwartet {ExpectedVersion}.");
        }

        _statusString = (delegate* unmanaged[Cdecl]<int, IntPtr>)Export(handle, "transcribe_status_string");
        _abiStructSize = (delegate* unmanaged[Cdecl]<int, nuint>)Export(handle, "transcribe_abi_struct_size");
        _logSet = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, IntPtr, IntPtr, void>, IntPtr, void>)Export(handle, "transcribe_log_set");
        _backendInitParamsInit = (delegate* unmanaged[Cdecl]<BackendInitParams*, void>)Export(handle, "transcribe_backend_init_params_init");
        _initBackendsEx = (delegate* unmanaged[Cdecl]<BackendInitParams*, int>)Export(handle, "transcribe_init_backends_ex");
        _backendAvailable = (delegate* unmanaged[Cdecl]<int, byte>)Export(handle, "transcribe_backend_available");
        _modelLoadParamsInit = (delegate* unmanaged[Cdecl]<ModelLoadParams*, void>)Export(handle, "transcribe_model_load_params_init");
        _modelLoadFile = (delegate* unmanaged[Cdecl]<IntPtr, ModelLoadParams*, IntPtr*, int>)Export(handle, "transcribe_model_load_file");
        _modelFree = (delegate* unmanaged[Cdecl]<IntPtr, void>)Export(handle, "transcribe_model_free");
        _modelBackend = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)Export(handle, "transcribe_model_backend");
        _modelSupports = (delegate* unmanaged[Cdecl]<IntPtr, int, byte>)Export(handle, "transcribe_model_supports");
        _modelDevice = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)Export(handle, "transcribe_model_device");
        _deviceInfoInit = (delegate* unmanaged[Cdecl]<DeviceInfo*, void>)Export(handle, "transcribe_device_info_init");
        _deviceGetInfo = (delegate* unmanaged[Cdecl]<IntPtr, DeviceInfo*, int>)Export(handle, "transcribe_device_get_info");
        _sessionParamsInit = (delegate* unmanaged[Cdecl]<SessionParams*, void>)Export(handle, "transcribe_session_params_init");
        _sessionInit = (delegate* unmanaged[Cdecl]<IntPtr, SessionParams*, IntPtr*, int>)Export(handle, "transcribe_session_init");
        _sessionFree = (delegate* unmanaged[Cdecl]<IntPtr, void>)Export(handle, "transcribe_session_free");
        _runParamsInit = (delegate* unmanaged[Cdecl]<RunParams*, void>)Export(handle, "transcribe_run_params_init");
        _run = (delegate* unmanaged[Cdecl]<IntPtr, float*, int, RunParams*, int>)Export(handle, "transcribe_run");
        _fullText = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)Export(handle, "transcribe_full_text");

        // A wrong layout would corrupt memory silently; the library reports its own sizes.
        CheckSize<ModelLoadParams>(AbiModelLoadParams);
        CheckSize<SessionParams>(AbiSessionParams);
        CheckSize<RunParams>(AbiRunParams);
        CheckSize<DeviceInfo>(AbiDeviceInfo);
        CheckSize<BackendInitParams>(AbiBackendInitParams);

        // Once, before the first backend or model, as the C API requires.
        _logSet(&OnNativeLog, IntPtr.Zero);
    }

    private static IntPtr Export(IntPtr handle, string name) => NativeLibrary.GetExport(handle, name);

    private static void CheckSize<T>(int abiId) where T : unmanaged
    {
        var native = _abiStructSize(abiId);
        if (native != (nuint)sizeof(T))
        {
            throw new InvalidOperationException(
                $"transcribe.cpp passt nicht zu Blitztext: {typeof(T).Name} hat {native} Bytes in der Bibliothek, {sizeof(T)} in Blitztext.");
        }
    }

    private static void InitBackends(Action<string>? log)
    {
        var directory = Marshal.StringToCoTaskMemUTF8(RuntimeDirectory);
        try
        {
            BackendInitParams parameters;
            _backendInitParamsInit(&parameters);
            parameters.ArtifactDir = directory;
            parameters.AllowedBackends = BackendMaskAll;
            _backendStatus = _initBackendsEx(&parameters);
        }
        finally
        {
            Marshal.FreeCoTaskMem(directory);
        }
        string[] lines;
        lock (StartupLines)
        {
            _collectStartupLines = false;
            lines = StartupLines.ToArray();
            StartupLines.Clear();
        }
        // The library names the devices it registered; used for the log only, never for a decision.
        foreach (var line in lines) log?.Invoke("transcribe.cpp: " + line);
    }

    // Called from any thread, also ggml worker threads. Must never throw.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeLog(int level, IntPtr message, IntPtr userData)
    {
        try
        {
            var text = Marshal.PtrToStringUTF8(message)?.Trim();
            if (string.IsNullOrEmpty(text) || level == LogLevelContinue) return;
            if (_collectStartupLines)
            {
                // While the backends start: keep the device summary for the log.
                lock (StartupLines)
                {
                    if (_collectStartupLines)
                    {
                        StartupLines.Add(text);
                        return;
                    }
                }
            }
            var log = _log;
            if (log is not null && level is LogLevelWarn or LogLevelError)
            {
                log((level == LogLevelError ? "transcribe.cpp error: " : "transcribe.cpp warning: ") + text);
            }
        }
        catch
        {
            // An exception must not cross into native code; there is nowhere left to report it.
        }
    }

    public static string StatusText(int status) =>
        _statusString is null ? $"Status {status}" : $"{Marshal.PtrToStringUTF8(_statusString(status))} ({status})";

    public static bool BackendAvailable(int backend) => _backendAvailable(backend) != 0;

    public static int LoadModel(string path, int backend, out IntPtr model)
    {
        var utf8Path = Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            ModelLoadParams parameters;
            _modelLoadParamsInit(&parameters);
            parameters.Backend = backend;
            IntPtr loaded;
            var status = _modelLoadFile(utf8Path, &parameters, &loaded);
            model = status == StatusOk ? loaded : IntPtr.Zero;
            return status;
        }
        finally
        {
            Marshal.FreeCoTaskMem(utf8Path);
        }
    }

    public static void FreeModel(IntPtr model)
    {
        if (model != IntPtr.Zero) _modelFree(model);
    }

    public static string ModelBackend(IntPtr model) => Marshal.PtrToStringUTF8(_modelBackend(model)) ?? "";

    public static bool ModelSupports(IntPtr model, int feature) => _modelSupports(model, feature) != 0;

    /// <summary>"NVIDIA GeForce RTX 3060 (vulkan, 12.0 GB)" or "" when the library tells nothing.</summary>
    public static string ModelDeviceDescription(IntPtr model)
    {
        var device = _modelDevice(model);
        if (device == IntPtr.Zero) return "";
        DeviceInfo info;
        _deviceInfoInit(&info);
        if (_deviceGetInfo(device, &info) != StatusOk) return "";
        var description = Marshal.PtrToStringUTF8(info.Description) ?? "";
        var kind = Marshal.PtrToStringUTF8(info.Kind) ?? "";
        var memory = info.MemoryTotal > 0 ? $", {info.MemoryTotal / 1e9:F1} GB" : "";
        return $"{description} ({kind}{memory})";
    }

    public static int CreateSession(IntPtr model, out IntPtr session)
    {
        SessionParams parameters;
        _sessionParamsInit(&parameters);
        IntPtr created;
        var status = _sessionInit(model, &parameters, &created);
        session = status == StatusOk ? created : IntPtr.Zero;
        return status;
    }

    public static void FreeSession(IntPtr session)
    {
        if (session != IntPtr.Zero) _sessionFree(session);
    }

    /// <summary>
    /// One transcription. <paramref name="language"/> null lets the model detect it; empty term
    /// lists and an empty prompt are not passed at all.
    /// </summary>
    public static int Run(IntPtr session, float[] samples, string? language, IReadOnlyList<string> vocabulary, string? prompt, out string text)
    {
        text = "";
        var allocations = new List<IntPtr>();
        try
        {
            RunParams parameters;
            _runParamsInit(&parameters);
            if (!string.IsNullOrEmpty(language)) parameters.Language = Utf8(language, allocations);
            if (vocabulary.Count > 0)
            {
                var array = Marshal.AllocCoTaskMem(IntPtr.Size * vocabulary.Count);
                allocations.Add(array);
                for (var i = 0; i < vocabulary.Count; i++)
                {
                    Marshal.WriteIntPtr(array, i * IntPtr.Size, Utf8(vocabulary[i], allocations));
                }
                parameters.Vocabulary = array;
                parameters.VocabularyCount = vocabulary.Count;
            }
            if (!string.IsNullOrEmpty(prompt)) parameters.Prompt = Utf8(prompt, allocations);

            int status;
            fixed (float* pcm = samples)
            {
                status = _run(session, pcm, samples.Length, &parameters);
            }
            if (status == StatusOk) text = Marshal.PtrToStringUTF8(_fullText(session)) ?? "";
            return status;
        }
        finally
        {
            foreach (var pointer in allocations) Marshal.FreeCoTaskMem(pointer);
        }
    }

    private static IntPtr Utf8(string value, List<IntPtr> allocations)
    {
        var pointer = Marshal.StringToCoTaskMemUTF8(value);
        allocations.Add(pointer);
        return pointer;
    }
}
