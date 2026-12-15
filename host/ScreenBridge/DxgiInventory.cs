// Also compiled by Measure-SameGpuHost.ps1 (Windows PowerShell 5.1). No device creation or desktop duplication.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace ScreenBridge
{
    public static class DxgiInventory
    {
        public sealed class Adapter
        {
            public string Name = "", Luid = "", VendorId = "", DeviceId = "";
            public ulong DedicatedMiB;
            public bool Software;
            public readonly List<string> Outputs = new List<string>();
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct AdapterDesc1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
            public uint Vendor, Device, Subsystem, Revision;
            public UIntPtr DedicatedVideo, DedicatedSystem, Shared;
            public uint Low, High, Flags;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct OutputDesc
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            public int Left, Top, Right, Bottom, Attached, Rotation;
            public IntPtr Monitor;
        }

        [DllImport("dxgi.dll", ExactSpelling = true)]
        static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate int Enumerate(IntPtr self, uint index, out IntPtr child);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate int GetAdapterDesc1(IntPtr self, out AdapterDesc1 desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate int GetOutputDesc(IntPtr self, out OutputDesc desc);

        // Slots in the Windows SDK dxgi.h COM vtables, including IUnknown and IDXGIObject.
        static T Method<T>(IntPtr instance, int slot) where T : class
        {
            if (instance == IntPtr.Zero) throw new ExternalException("DXGI returned a null interface.");
            var address = Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(address, typeof(T));
        }

        static IEnumerable<IntPtr> Children(IntPtr parent, int slot)
        {
            var next = Method<Enumerate>(parent, slot);
            for (uint i = 0; ; i++)
            {
                IntPtr child;
                int result = next(parent, i, out child);
                if (result == unchecked((int)0x887A0002)) yield break; // DXGI_ERROR_NOT_FOUND
                Marshal.ThrowExceptionForHR(result);
                try { yield return child; }
                finally { if (child != IntPtr.Zero) Marshal.Release(child); }
            }
        }

        public static Adapter[] Read()
        {
            var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
            IntPtr factory;
            Marshal.ThrowExceptionForHR(CreateDXGIFactory1(ref iid, out factory));
            try
            {
                var adapters = new List<Adapter>();
                foreach (var adapter in Children(factory, 12)) // EnumAdapters1
                {
                    AdapterDesc1 desc;
                    Marshal.ThrowExceptionForHR(Method<GetAdapterDesc1>(adapter, 10)(adapter, out desc));
                    var item = new Adapter {
                        Name = desc.Description, Luid = string.Format("{0:X8}:{1:X8}", desc.High, desc.Low),
                        VendorId = desc.Vendor.ToString("X4"), DeviceId = desc.Device.ToString("X4"),
                        DedicatedMiB = desc.DedicatedVideo.ToUInt64() >> 20, Software = (desc.Flags & 2) != 0
                    };
                    foreach (var output in Children(adapter, 7)) // EnumOutputs
                    {
                        OutputDesc display;
                        Marshal.ThrowExceptionForHR(Method<GetOutputDesc>(output, 7)(output, out display));
                        if (display.Attached != 0) item.Outputs.Add(display.DeviceName);
                    }
                    adapters.Add(item);
                }
                return adapters.ToArray();
            }
            finally { if (factory != IntPtr.Zero) Marshal.Release(factory); }
        }
    }
}
