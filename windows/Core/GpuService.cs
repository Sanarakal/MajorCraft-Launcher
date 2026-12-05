using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace MajorCraftLauncher.Core
{
    public sealed class GpuAdapterInfo
    {
        public string Name { get; set; }
        public uint VendorId { get; set; }
        public ulong DedicatedVramMb { get; set; }
        public ulong SharedMemMb { get; set; }
        public bool IsSoftware { get; set; }
        public bool IsDiscrete { get; set; }
        public string RecommendedPreset { get; set; } // "ultra" | "fast" | "off"

        public string ShortBadge
        {
            get
            {
                string clean = (Name ?? "GPU")
                    .Replace("NVIDIA GeForce ", "")
                    .Replace("AMD Radeon(TM) ", "Radeon ")
                    .Replace("AMD Radeon ", "Radeon ")
                    .Replace("Intel(R) ", "Intel ")
                    .Replace(" Graphics", "")
                    .Trim();
                if (clean.Length > 26) clean = clean.Substring(0, 26).Trim() + "…";
                if (DedicatedVramMb >= 1024)
                    return string.Format("{0} · {1:0.#} ГБ", clean, DedicatedVramMb / 1024.0);
                return clean;
            }
        }
    }

    /// <summary>
    /// Native DXGI GPU detection (no slow/32-bit-overflow WMI) + Windows per-app High-Performance GPU routing
    /// for hybrid laptops (HKCU\Software\Microsoft\DirectX\UserGpuPreferences) + Iris shader preset manager.
    /// </summary>
    public static class GpuService
    {
        public const string PresetAuto = "auto";
        public const string PresetUltra = "ultra";
        public const string PresetFast = "fast";
        public const string PresetOff = "off";

        public const string ShaderUltraFile = "ComplementaryReimagined_r5.10.1.zip";
        public const string ShaderFastFile = "MakeUp-UltraFast-9.6b.zip";

        private const uint VendorNvidia = 0x10DE;
        private const uint VendorAmd = 0x1002;
        private const uint VendorIntel = 0x8086;
        private const uint DxgiAdapterFlagSoftware = 2;
        private const int DxgiErrorNotFound = unchecked((int)0x887A0002);

        private static GpuAdapterInfo cachedBest;

        public static GpuAdapterInfo DetectPrimaryGpu()
        {
            if (cachedBest != null) return cachedBest;
            var adapters = EnumerateDxgiAdapters();
            cachedBest = SelectBestAdapter(adapters);
            return cachedBest;
        }

        public static List<GpuAdapterInfo> EnumerateDxgiAdapters()
        {
            var result = new List<GpuAdapterInfo>();
            IntPtr factoryPtr = IntPtr.Zero;
            try
            {
                Guid iidFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
                int hr = CreateDXGIFactory1(ref iidFactory1, out factoryPtr);
                if (hr != 0 || factoryPtr == IntPtr.Zero) return result;

                IntPtr vtbl = Marshal.ReadIntPtr(factoryPtr);
                // IDXGIFactory1::EnumAdapters1 is vtable slot 12 (IUnknown:3 + IDXGIObject:4 + IDXGIFactory:5)
                IntPtr enumPtr = Marshal.ReadIntPtr(vtbl, 12 * IntPtr.Size);
                var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Delegate>(enumPtr);

                for (uint i = 0; i < 16; i++)
                {
                    IntPtr adapterPtr;
                    int ehr = enumAdapters1(factoryPtr, i, out adapterPtr);
                    if (ehr == DxgiErrorNotFound || ehr != 0 || adapterPtr == IntPtr.Zero)
                        break;

                    try
                    {
                        IntPtr aVtbl = Marshal.ReadIntPtr(adapterPtr);
                        // IDXGIAdapter1::GetDesc1 is vtable slot 10 (IUnknown:3 + IDXGIObject:4 + IDXGIAdapter:3)
                        IntPtr descPtr = Marshal.ReadIntPtr(aVtbl, 10 * IntPtr.Size);
                        var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(descPtr);

                        DXGI_ADAPTER_DESC1 desc;
                        if (getDesc1(adapterPtr, out desc) == 0)
                        {
                            bool isSw = (desc.Flags & DxgiAdapterFlagSoftware) != 0;
                            ulong vramMb = desc.DedicatedVideoMemory.ToUInt64() / (1024UL * 1024UL);
                            ulong sharedMb = desc.SharedSystemMemory.ToUInt64() / (1024UL * 1024UL);
                            string name = (desc.Description ?? "").Trim();
                            var info = ClassifyAdapter(name, desc.VendorId, vramMb, sharedMb, isSw);
                            result.Add(info);
                        }
                    }
                    finally
                    {
                        Marshal.Release(adapterPtr);
                    }
                }
            }
            catch { }
            finally
            {
                if (factoryPtr != IntPtr.Zero)
                    Marshal.Release(factoryPtr);
            }
            return result;
        }

        public static GpuAdapterInfo ClassifyAdapter(string name, uint vendorId, ulong dedicatedVramMb, ulong sharedMemMb, bool isSoftware)
        {
            string n = name ?? "Unknown GPU";
            bool looksIntegratedIntel = vendorId == VendorIntel &&
                (n.IndexOf("Arc", StringComparison.OrdinalIgnoreCase) < 0 || dedicatedVramMb < 2048);
            bool looksIntegratedAmd = vendorId == VendorAmd && dedicatedVramMb < 1536;
            bool isDiscrete = !isSoftware && !looksIntegratedIntel && !looksIntegratedAmd &&
                (vendorId == VendorNvidia || vendorId == VendorAmd || vendorId == VendorIntel) && dedicatedVramMb >= 1536;

            string preset;
            if (isSoftware)
            {
                preset = PresetOff;
            }
            else if (isDiscrete && dedicatedVramMb >= 3800)
            {
                preset = PresetUltra;
            }
            else if (isDiscrete && dedicatedVramMb >= 1800)
            {
                preset = PresetFast;
            }
            else if (!isDiscrete && (n.IndexOf("780M", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("880M", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("890M", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("680M", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Arc", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Iris Xe", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                preset = PresetFast;
            }
            else
            {
                preset = PresetOff;
            }

            return new GpuAdapterInfo
            {
                Name = n,
                VendorId = vendorId,
                DedicatedVramMb = dedicatedVramMb,
                SharedMemMb = sharedMemMb,
                IsSoftware = isSoftware,
                IsDiscrete = isDiscrete,
                RecommendedPreset = preset
            };
        }

        public static GpuAdapterInfo SelectBestAdapter(List<GpuAdapterInfo> adapters)
        {
            if (adapters == null || adapters.Count == 0)
            {
                return new GpuAdapterInfo
                {
                    Name = "Видеокарта Windows",
                    DedicatedVramMb = 0,
                    IsDiscrete = false,
                    RecommendedPreset = PresetFast
                };
            }

            return adapters
                .OrderBy(a => a.IsSoftware ? 1 : 0)
                .ThenByDescending(a => a.IsDiscrete ? 1 : 0)
                .ThenByDescending(a => a.DedicatedVramMb)
                .First();
        }

        public static string ResolveEffectivePreset(string configuredPreset, GpuAdapterInfo gpu)
        {
            string p = (configuredPreset ?? PresetAuto).Trim().ToLowerInvariant();
            if (p == PresetUltra || p == PresetFast || p == PresetOff)
                return p;
            return gpu?.RecommendedPreset ?? PresetFast;
        }

        public static string GetPresetDisplayName(string preset, GpuAdapterInfo gpu = null)
        {
            switch ((preset ?? PresetAuto).Trim().ToLowerInvariant())
            {
                case PresetUltra: return "Ультра · Complementary";
                case PresetFast: return "Баланс · MakeUp Fast";
                case PresetOff: return "Макс FPS · Без шейдеров";
                default:
                    string rec = gpu?.RecommendedPreset ?? PresetFast;
                    return "Авто (" + GetPresetShortName(rec) + ")";
            }
        }

        public static string GetPresetShortName(string effectivePreset)
        {
            switch ((effectivePreset ?? "").Trim().ToLowerInvariant())
            {
                case PresetUltra: return "Complementary";
                case PresetFast: return "MakeUp Fast";
                default: return "Без шейдеров";
            }
        }

        /// <summary>
        /// Registers javaw.exe as High-Performance GPU in HKCU\Software\Microsoft\DirectX\UserGpuPreferences
        /// (no administrator privileges required). Fixes low FPS on hybrid NVIDIA Optimus / AMD laptops.
        /// </summary>
        public static bool EnsureHighPerformanceGpuPreference(string javawPath, Action<string> log = null)
        {
            if (string.IsNullOrWhiteSpace(javawPath) || !File.Exists(javawPath)) return false;
            try
            {
                string fullPath = Path.GetFullPath(javawPath);
                const string keyPath = @"Software\Microsoft\DirectX\UserGpuPreferences";
                using (var key = Registry.CurrentUser.CreateSubKey(keyPath))
                {
                    if (key == null) return false;
                    string current = key.GetValue(fullPath) as string;
                    if (!string.Equals(current, "GpuPreference=2;", StringComparison.OrdinalIgnoreCase))
                    {
                        key.SetValue(fullPath, "GpuPreference=2;", RegistryValueKind.String);
                        log?.Invoke("[GPU] Назначена высокопроизводительная видеокарта Windows (GpuPreference=2) для " + Path.GetFileName(fullPath));
                    }
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Safely updates enableShaders & shaderPack inside config/iris.properties without clobbering other Iris keys.
        /// </summary>
        public static void ApplyIrisPreset(string instanceDir, string effectivePreset, Action<string> log = null)
        {
            if (string.IsNullOrWhiteSpace(instanceDir)) return;
            string configDir = Path.Combine(instanceDir, "config");
            string irisPath = Path.Combine(configDir, "iris.properties");
            Directory.CreateDirectory(configDir);

            bool enableShaders = effectivePreset == PresetUltra || effectivePreset == PresetFast;
            string shaderPack = effectivePreset == PresetFast ? ShaderFastFile : ShaderUltraFile;

            var lines = new List<string>();
            if (File.Exists(irisPath))
            {
                try { lines.AddRange(File.ReadAllLines(irisPath, LauncherConfig.Utf8NoBom)); }
                catch { }
            }
            else
            {
                lines.Add("# МайорКрафт · Iris Shaders (вкл/выкл в игре: клавиша K)");
                lines.Add("enableDebugOptions=false");
                lines.Add("disableUpdateMessage=true");
                lines.Add("maxShadowRenderDistance=12");
                lines.Add("colorSpace=SRGB");
            }

            SetPropLine(lines, "enableShaders", enableShaders ? "true" : "false");
            if (enableShaders)
                SetPropLine(lines, "shaderPack", shaderPack);

            LauncherConfig.AtomicWriteBytes(irisPath, LauncherConfig.Utf8NoBom.GetBytes(string.Join("\n", lines) + "\n"));
            log?.Invoke("[GPU] Пресет графики: " + (enableShaders ? shaderPack : "Без шейдеров (макс. FPS)"));
        }

        private static void SetPropLine(List<string> lines, string key, string value)
        {
            string prefix = key + "=";
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].TrimStart().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = prefix + value;
                    return;
                }
            }
            lines.Add(prefix + value);
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int EnumAdapters1Delegate(IntPtr factory, uint adapterIndex, out IntPtr adapter);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetDesc1Delegate(IntPtr adapter, out DXGI_ADAPTER_DESC1 desc);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DXGI_ADAPTER_DESC1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Description;
            public uint VendorId;
            public uint DeviceId;
            public uint SubSysId;
            public uint Revision;
            public UIntPtr DedicatedVideoMemory;
            public UIntPtr DedicatedSystemMemory;
            public UIntPtr SharedSystemMemory;
            public long AdapterLuid;
            public uint Flags;
        }

        [DllImport("dxgi.dll", ExactSpelling = true)]
        private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);
    }
}
