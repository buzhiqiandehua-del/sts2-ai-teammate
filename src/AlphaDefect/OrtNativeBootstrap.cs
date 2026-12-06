using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Threading;
using Microsoft.ML.OnnxRuntime;

namespace AiTeammate.AlphaDefect
{
    /// <summary>
    /// Directive #5.248 / #5.249:
    /// - Registers managed AssemblyLoadContext.Resolving + AppDomain.AssemblyResolve BEFORE any
    ///   method referencing Microsoft.ML.OnnxRuntime types is JITted, so Godot 4 mod ALCs
    ///   (where AppContext.BaseDirectory is data_sts2_windows_x86_64\) load
    ///   Microsoft.ML.OnnxRuntime.dll cleanly from mods\AiTeammate\.
    /// - Registers NativeLibrary.SetDllImportResolver on Microsoft.ML.OnnxRuntime so native
    ///   onnxruntime.dll resolves cleanly across live Godot, multi-worker headless, and dotnet exec.
    /// - Keeps all Microsoft.ML.OnnxRuntime type tokens isolated in a NoInlining inner class.
    /// </summary>
    public static class OrtNativeBootstrap
    {
        private static readonly object _initLock = new object();
        private static bool _managedResolverRegistered;
        private static bool _initialized;
        private static bool _nativeResolverRegistered;
        private static bool _nativeProbeFailureLogged;
        private static int _startupBannerLogged;
        private static string _resolvedNativePath;
        private static string _resolvedManagedPath;
        private static string _lastError;

        public static string ResolvedNativePath
        {
            get { return _resolvedNativePath; }
        }

        public static string ResolvedManagedPath
        {
            get { return _resolvedManagedPath; }
        }

        public static string LastError
        {
            get { return _lastError; }
        }

        public static void EnsureManagedAssemblyResolverRegistered()
        {
            if (_managedResolverRegistered) return;
            lock (_initLock)
            {
                if (_managedResolverRegistered) return;
                try
                {
                    Assembly selfAsm = typeof(OrtNativeBootstrap).Assembly;
                    AssemblyLoadContext modAlc = AssemblyLoadContext.GetLoadContext(selfAsm);
                    if (modAlc != null)
                    {
                        modAlc.Resolving += ResolveManagedAssembly;
                    }
                    AssemblyLoadContext defAlc = AssemblyLoadContext.Default;
                    if (defAlc != null && !object.ReferenceEquals(defAlc, modAlc))
                    {
                        defAlc.Resolving += ResolveManagedAssembly;
                    }
                    AppDomain.CurrentDomain.AssemblyResolve += ResolveManagedAssemblyDomain;
                }
                catch (Exception ex)
                {
                    _lastError = "ManagedResolverInit: " + ex.GetType().Name + ": " + ex.Message;
                    HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] " + _lastError);
                }
                finally
                {
                    _managedResolverRegistered = true;
                }
            }
        }

        public static void LogStartupBannerIfSelected()
        {
            try
            {
                string raw = Environment.GetEnvironmentVariable("AITEAMMATE_MACRO_BACKEND");
                if (string.IsNullOrEmpty(raw)) return;
                string norm = raw.Trim().ToLowerInvariant();
                if (norm != "alphadefect" && norm != "ad" && norm != "onnx") return;
                if (Interlocked.CompareExchange(ref _startupBannerLogged, 1, 0) == 0)
                {
                    HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] startup backend=alphadefect");
                }
            }
            catch { }
        }

        /// <summary>
        /// Directive #5.264 Task 3:
        /// Pure static gate evaluating native onnxruntime.dll probe results without setting false-positive success.
        /// </summary>
        public static bool EvaluateNativeProbeResult(string probedPath, bool loadSucceeded, out string error)
        {
            if (string.IsNullOrEmpty(probedPath))
            {
                error = "onnxruntime.dll not found in mod/workshop directories";
                return false;
            }
            if (!loadSucceeded)
            {
                error = "NativeLibrary.TryLoad failed for " + probedPath + " (missing VC++ Redistributable or blocked)";
                return false;
            }
            error = null;
            return true;
        }

        public static bool EnsureInitialized()
        {
            EnsureManagedAssemblyResolverRegistered();
            LogStartupBannerIfSelected();
            if (_initialized) return true;
            lock (_initLock)
            {
                if (_initialized) return true;
                try
                {
                    if (!_nativeResolverRegistered)
                    {
                        OrtNativeInner.InstallNativeResolver(ResolveOrtLibrary);
                        _nativeResolverRegistered = true;
                    }
                    string probedPath = FindExistingNativeDll();
                    IntPtr handle = IntPtr.Zero;
                    bool loadSucceeded = !string.IsNullOrEmpty(probedPath)
                        && NativeLibrary.TryLoad(probedPath, out handle)
                        && handle != IntPtr.Zero;
                    string probeError;
                    if (!EvaluateNativeProbeResult(probedPath, loadSucceeded, out probeError))
                    {
                        _lastError = probeError;
                        if (!_nativeProbeFailureLogged)
                        {
                            _nativeProbeFailureLogged = true;
                            BattleTraceRecorder.SafePrint("[AiTeammate][AlphaDefect] " + probeError);
                        }
                        return false;
                    }
                    _resolvedNativePath = probedPath;
                    _initialized = true;
                    _lastError = null;
                    return true;
                }
                catch (Exception ex)
                {
                    _lastError = ex.GetType().Name + ": " + ex.Message;
                    if (!_nativeProbeFailureLogged)
                    {
                        _nativeProbeFailureLogged = true;
                        BattleTraceRecorder.SafePrint("[AiTeammate][AlphaDefect] OrtNativeBootstrap.EnsureInitialized error: " + _lastError);
                    }
                    return false;
                }
            }
        }

        public static bool TryProbeNativeLoad(out string resolvedPath, out string error)
        {
            bool ok = EnsureInitialized();
            if (!ok)
            {
                resolvedPath = _resolvedNativePath;
                error = _lastError ?? "init-failed";
                return false;
            }
            if (!string.IsNullOrEmpty(_resolvedNativePath) && File.Exists(_resolvedNativePath))
            {
                resolvedPath = _resolvedNativePath;
                error = null;
                return true;
            }
            string candidate = FindExistingNativeDll();
            if (!string.IsNullOrEmpty(candidate))
            {
                IntPtr handle;
                if (NativeLibrary.TryLoad(candidate, out handle) && handle != IntPtr.Zero)
                {
                    _resolvedNativePath = candidate;
                    resolvedPath = candidate;
                    error = null;
                    return true;
                }
            }
            resolvedPath = _resolvedNativePath;
            error = _lastError ?? "onnxruntime.dll not found";
            return false;
        }

        public static IList<string> GetCandidateModDirs()
        {
            List<string> dirs = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string envNative = null;
            try { envNative = Environment.GetEnvironmentVariable("AITEAMMATE_ORT_NATIVE_PATH"); }
            catch { }
            if (!string.IsNullOrEmpty(envNative))
            {
                try { AddUniqueDir(dirs, seen, Path.GetDirectoryName(envNative)); }
                catch { }
            }

            try
            {
                string asmLoc = typeof(OrtNativeBootstrap).Assembly.Location;
                if (!string.IsNullOrEmpty(asmLoc)) AddUniqueDir(dirs, seen, Path.GetDirectoryName(asmLoc));
            }
            catch { }

            try
            {
                Assembly[] loadedAsms = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < loadedAsms.Length; i++)
                {
                    Assembly a = loadedAsms[i];
                    if (a == null) continue;
                    string an = a.GetName().Name;
                    if (string.Equals(an, "Microsoft.ML.OnnxRuntime", StringComparison.OrdinalIgnoreCase))
                    {
                        string loc = a.Location;
                        if (!string.IsNullOrEmpty(loc)) AddUniqueDir(dirs, seen, Path.GetDirectoryName(loc));
                    }
                }
            }
            catch { }

            try { AddUniqueDir(dirs, seen, AppContext.BaseDirectory); }
            catch { }
            try
            {
                string baseDir = AppContext.BaseDirectory;
                if (!string.IsNullOrEmpty(baseDir))
                {
                    AddUniqueDir(dirs, seen, Path.Combine(baseDir, "mods", "AiTeammate"));
                }
            }
            catch { }
            try
            {
                string asmLoc = typeof(OrtNativeBootstrap).Assembly.Location;
                if (!string.IsNullOrEmpty(asmLoc))
                {
                    string asmDir = Path.GetDirectoryName(asmLoc);
                    if (!string.IsNullOrEmpty(asmDir))
                    {
                        AddUniqueDir(dirs, seen, Path.Combine(asmDir, "lib", "onnxruntime"));
                    }
                }
            }
            catch { }
            return dirs;
        }

        public static IList<string> GetCandidateNativePaths()
        {
            List<string> paths = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string envPath = null;
            try { envPath = Environment.GetEnvironmentVariable("AITEAMMATE_ORT_NATIVE_PATH"); }
            catch { }
            AddUniquePath(paths, seen, envPath);

            IList<string> dirs = GetCandidateModDirs();
            for (int i = 0; i < dirs.Count; i++)
            {
                string root = dirs[i];
                if (string.IsNullOrEmpty(root)) continue;
                AddUniquePath(paths, seen, Path.Combine(root, "onnxruntime.dll"));
                AddUniquePath(paths, seen, Path.Combine(root, "runtimes", "win-x64", "native", "onnxruntime.dll"));
            }
            return paths;
        }

        private static Assembly ResolveManagedAssembly(AssemblyLoadContext context, AssemblyName assemblyName)
        {
            return ResolveManagedCore(context, assemblyName);
        }

        private static Assembly ResolveManagedAssemblyDomain(object sender, ResolveEventArgs args)
        {
            if (args == null || string.IsNullOrEmpty(args.Name)) return null;
            AssemblyName an;
            try { an = new AssemblyName(args.Name); }
            catch { return null; }
            AssemblyLoadContext targetAlc = AssemblyLoadContext.GetLoadContext(typeof(OrtNativeBootstrap).Assembly);
            return ResolveManagedCore(targetAlc, an);
        }

        private static Assembly ResolveManagedCore(AssemblyLoadContext targetAlc, AssemblyName assemblyName)
        {
            if (assemblyName == null || string.IsNullOrEmpty(assemblyName.Name)) return null;
            string simpleName = assemblyName.Name;
            bool isOrtOrCompanion = string.Equals(simpleName, "Microsoft.ML.OnnxRuntime", StringComparison.OrdinalIgnoreCase)
                || simpleName.StartsWith("Microsoft.ML.OnnxRuntime", StringComparison.OrdinalIgnoreCase);

            // Return already-loaded instance in this ALC if present
            if (targetAlc != null)
            {
                try
                {
                    foreach (Assembly asm in targetAlc.Assemblies)
                    {
                        if (asm != null && string.Equals(asm.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
                        {
                            return asm;
                        }
                    }
                }
                catch { }
            }

            // Probe mod directory (and companion dirs) for any companion managed DLL
            IList<string> dirs = GetCandidateModDirs();
            for (int i = 0; i < dirs.Count; i++)
            {
                string dir = dirs[i];
                if (string.IsNullOrEmpty(dir)) continue;
                string candidate = Path.Combine(dir, simpleName + ".dll");
                if (!File.Exists(candidate)) continue;

                // Avoid hijacking BCL / game assemblies unless it lives inside the mod dir and is ORT or mod-private
                if (!isOrtOrCompanion && string.Equals(dir, AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                try
                {
                    Assembly loaded = (targetAlc != null)
                        ? targetAlc.LoadFromAssemblyPath(candidate)
                        : Assembly.LoadFrom(candidate);
                    if (loaded != null)
                    {
                        if (string.Equals(simpleName, "Microsoft.ML.OnnxRuntime", StringComparison.OrdinalIgnoreCase))
                        {
                            _resolvedManagedPath = candidate;
                        }
                        return loaded;
                    }
                }
                catch (Exception ex)
                {
                    HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] ResolveManagedCore load error (" + candidate + "): " + ex.GetType().Name + ": " + ex.Message);
                }
            }
            return null;
        }

        private static string FindExistingNativeDll()
        {
            IList<string> candidates = GetCandidateNativePaths();
            for (int i = 0; i < candidates.Count; i++)
            {
                string p = candidates[i];
                if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
            }
            return null;
        }

        private static void AddUniqueDir(List<string> dirs, HashSet<string> seen, string d)
        {
            if (string.IsNullOrEmpty(d)) return;
            try
            {
                string full = Path.GetFullPath(d);
                if (seen.Add(full)) dirs.Add(full);
            }
            catch
            {
                if (seen.Add(d)) dirs.Add(d);
            }
        }

        private static void AddUniquePath(List<string> paths, HashSet<string> seen, string p)
        {
            if (string.IsNullOrEmpty(p)) return;
            try
            {
                string full = Path.GetFullPath(p);
                if (seen.Add(full)) paths.Add(full);
            }
            catch
            {
                if (seen.Add(p)) paths.Add(p);
            }
        }

        private static IntPtr ResolveOrtLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        {
            if (string.IsNullOrEmpty(libraryName)) return IntPtr.Zero;
            if (!IsOnnxRuntimeLibraryName(libraryName)) return IntPtr.Zero;

            string fileName = libraryName.IndexOf("providers_shared", StringComparison.OrdinalIgnoreCase) >= 0
                ? "onnxruntime_providers_shared.dll"
                : "onnxruntime.dll";

            IList<string> basePaths = GetCandidateNativePaths();
            for (int i = 0; i < basePaths.Count; i++)
            {
                string dir = Path.GetDirectoryName(basePaths[i]);
                if (string.IsNullOrEmpty(dir)) continue;
                string probe = Path.Combine(dir, fileName);
                if (!File.Exists(probe)) continue;
                IntPtr handle;
                if (NativeLibrary.TryLoad(probe, out handle) && handle != IntPtr.Zero)
                {
                    if (string.Equals(fileName, "onnxruntime.dll", StringComparison.OrdinalIgnoreCase))
                    {
                        _resolvedNativePath = probe;
                    }
                    return handle;
                }
            }
            return IntPtr.Zero;
        }

        private static bool IsOnnxRuntimeLibraryName(string libraryName)
        {
            return string.Equals(libraryName, "onnxruntime", StringComparison.OrdinalIgnoreCase)
                || string.Equals(libraryName, "onnxruntime.dll", StringComparison.OrdinalIgnoreCase)
                || string.Equals(libraryName, "libonnxruntime", StringComparison.OrdinalIgnoreCase)
                || string.Equals(libraryName, "onnxruntime_providers_shared", StringComparison.OrdinalIgnoreCase)
                || string.Equals(libraryName, "onnxruntime_providers_shared.dll", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Isolated nested class so JITting OrtNativeBootstrap.EnsureManagedAssemblyResolverRegistered()
        /// never resolves Microsoft.ML.OnnxRuntime types beforehand.
        /// </summary>
        private static class OrtNativeInner
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            public static void InstallNativeResolver(DllImportResolver resolver)
            {
                Assembly ortAssembly = typeof(InferenceSession).Assembly;
                NativeLibrary.SetDllImportResolver(ortAssembly, resolver);
            }
        }
    }
}
