using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using ManagedBass;
using ManagedBass.Fx;

namespace AIDJ.Core.Services
{
    public static class NativeBassResolver
    {
        private static bool _registered;

        public static void Register()
        {
            if (_registered) return;
            _registered = true;

            NativeLibrary.SetDllImportResolver(typeof(Bass).Assembly, Resolve);
            NativeLibrary.SetDllImportResolver(typeof(BassFx).Assembly, Resolve);
        }

        public static void LoadOptionalPlugins()
        {
            string rid;
            string aacFile;

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                rid = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";
                aacFile = "libbass_aac.so";
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                rid = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
                aacFile = "bass_aac.dll";
            }
            else
            {
                return; // macOS supports AAC/M4A natively via CoreAudio inside BASS
            }

            string pluginPath = Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", aacFile);
            if (File.Exists(pluginPath))
            {
                Bass.PluginLoad(pluginPath);
            }
        }

        private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        {
            if (libraryName != "bass" && libraryName != "bass_fx")
                return IntPtr.Zero;

            string rid;
            string fileName;

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                rid = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
                fileName = $"{libraryName}.dll";
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                rid = "osx";
                fileName = $"lib{libraryName}.dylib";
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                rid = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";
                fileName = $"lib{libraryName}.so";
            }
            else
            {
                return IntPtr.Zero;
            }

            // Ensure base BASS library is loaded first when loading BASS_FX (needed on macOS/Windows)
            if (libraryName == "bass_fx")
            {
                Resolve("bass", typeof(Bass).Assembly, searchPath);
            }

            string runtimeCandidate = Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", fileName);
            if (File.Exists(runtimeCandidate) && NativeLibrary.TryLoad(runtimeCandidate, out IntPtr handle))
            {
                return handle;
            }

            string flatCandidate = Path.Combine(AppContext.BaseDirectory, fileName);
            if (File.Exists(flatCandidate) && NativeLibrary.TryLoad(flatCandidate, out handle))
            {
                return handle;
            }

            return IntPtr.Zero;
        }
    }
}
