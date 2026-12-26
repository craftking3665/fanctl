// NVIDIA GPUs via NVML (nvml.dll comes with the graphics driver). Reading works for everyone,
// setting fans needs admin rights. Port of src/nvml.rs of craftking3665/fanctl (MIT).

using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Fanctl
{
    public class Nvml
    {
        const string Dll = "nvml.dll";
        const DllImportSearchPath Sys = DllImportSearchPath.System32;

        [DllImport(Dll), DefaultDllImportSearchPaths(Sys)] static extern int nvmlInit_v2();
        [DllImport(Dll), DefaultDllImportSearchPaths(Sys)] static extern int nvmlShutdown();
        [DllImport(Dll), DefaultDllImportSearchPaths(Sys)] static extern IntPtr nvmlErrorString(int r);
        [DllImport(Dll), DefaultDllImportSearchPaths(Sys)] static extern int nvmlDeviceGetCount_v2(out uint n);
        [DllImport(Dll), DefaultDllImportSearchPaths(Sys)] static extern int nvmlDeviceGetHandleByIndex_v2(uint i, out IntPtr d);
        [DllImport(Dll, CharSet = CharSet.Ansi), DefaultDllImportSearchPaths(Sys)] static extern int nvmlDeviceGetName(IntPtr d, StringBuilder b, uint len);
        [DllImport(Dll), DefaultDllImportSearchPaths(Sys)] static extern int nvmlDeviceGetTemperature(IntPtr d, int sensor, out uint t);
        [DllImport(Dll), DefaultDllImportSearchPaths(Sys)] static extern int nvmlDeviceGetNumFans(IntPtr d, out uint n);
        [DllImport(Dll), DefaultDllImportSearchPaths(Sys)] static extern int nvmlDeviceGetFanSpeed_v2(IntPtr d, uint fan, out uint s);
        [DllImport(Dll), DefaultDllImportSearchPaths(Sys)] static extern int nvmlDeviceGetMinMaxFanSpeed(IntPtr d, out uint lo, out uint hi);
        [DllImport(Dll), DefaultDllImportSearchPaths(Sys)] static extern int nvmlDeviceGetFanControlPolicy_v2(IntPtr d, uint fan, out uint policy);
        [DllImport(Dll), DefaultDllImportSearchPaths(Sys)] static extern int nvmlDeviceSetFanControlPolicy(IntPtr d, uint fan, uint policy);
        [DllImport(Dll), DefaultDllImportSearchPaths(Sys)] static extern int nvmlDeviceSetFanSpeed_v2(IntPtr d, uint fan, uint pct);
        [DllImport(Dll), DefaultDllImportSearchPaths(Sys)] static extern int nvmlDeviceSetDefaultFanSpeed_v2(IntPtr d, uint fan);

        static Nvml inst;
        static string loadError;

        IntPtr[] dev = new IntPtr[0];
        double lastInit;

        protected Nvml() { }

        public static Nvml Get()
        {
            if (inst != null) return inst;
            while (loadError == null)
            {
                try
                {
                    Nvml n = new Nvml();
                    n.Init();
                    return inst = n;
                }
                catch (FanctlException e)
                {
                    if (Program.RetryAtBoot()) continue; // the graphics driver may not be ready yet
                    loadError = e.Message;
                }
            }
            throw new FanctlException(loadError);
        }

        /// For tests
        public static void Replace(Nvml fake) { inst = fake; }

        void Init()
        {
            lastInit = Clock.Now;
            try
            {
                Ok(nvmlInit_v2());
                uint n;
                Ok(nvmlDeviceGetCount_v2(out n));
                IntPtr[] d = new IntPtr[n];
                for (uint i = 0; i < n; i++) Ok(nvmlDeviceGetHandleByIndex_v2(i, out d[i]));
                dev = d;
            }
            catch (DllNotFoundException) { throw new FanctlException("nvml.dll fehlt (kein NVIDIA-Treiber installiert)"); }
            catch (EntryPointNotFoundException e) { throw new FanctlException("NVIDIA-Treiber zu alt: " + e.Message); }
        }

        /// After a driver update or reset the old session is dead: open a new one, at most every 10 s.
        void Reopen()
        {
            if (Clock.Now - lastInit < 10) return;
            nvmlShutdown();
            try { Init(); Log.Line("NVML neu verbunden"); }
            catch (FanctlException) { }
        }

        static void Ok(int r)
        {
            if (r == 0) return;
            IntPtr s = nvmlErrorString(r);
            throw new FanctlException("NVML: " + (s == IntPtr.Zero ? "Fehler " + r : Marshal.PtrToStringAnsi(s)));
        }

        IntPtr Dev(int gpu)
        {
            if (gpu >= dev.Length) throw new FanctlException("NVIDIA-Karte " + gpu + " nicht gefunden");
            return dev[gpu];
        }

        public virtual int Count { get { return dev.Length; } }
        public virtual string Name(int gpu)
        {
            StringBuilder b = new StringBuilder(96);
            Ok(nvmlDeviceGetName(Dev(gpu), b, 96));
            return b.ToString();
        }
        public virtual double Temp(int gpu)
        {
            uint t;
            int r = nvmlDeviceGetTemperature(Dev(gpu), 0, out t);
            if (r != 0) Reopen();
            Ok(r);
            return t;
        }
        public virtual int Fans(int gpu) { uint n; Ok(nvmlDeviceGetNumFans(Dev(gpu), out n)); return (int)n; }
        public virtual int Speed(int gpu, int fan) { uint s; Ok(nvmlDeviceGetFanSpeed_v2(Dev(gpu), (uint)fan, out s)); return (int)s; }
        public virtual void MinMax(int gpu, out int lo, out int hi)
        {
            uint a, b;
            if (nvmlDeviceGetMinMaxFanSpeed(Dev(gpu), out a, out b) != 0) { a = 0; b = 100; }
            lo = (int)a; hi = (int)b;
        }
        /// true = a program holds the fan, false = the driver's automatic is active
        public virtual bool Manual(int gpu, int fan) { uint p; return nvmlDeviceGetFanControlPolicy_v2(Dev(gpu), (uint)fan, out p) == 0 && p != 0; }

        public virtual void Set(int gpu, int fan, int pct) { Ok(nvmlDeviceSetFanSpeed_v2(Dev(gpu), (uint)fan, (uint)pct)); }

        /// Back to the driver's automatic, and check that it really is active again.
        public virtual void SetDefault(int gpu, int fan)
        {
            int r = nvmlDeviceSetDefaultFanSpeed_v2(Dev(gpu), (uint)fan);
            if (r != 0 || Manual(gpu, fan)) r = nvmlDeviceSetFanControlPolicy(Dev(gpu), (uint)fan, 0);
            Ok(r);
            if (Manual(gpu, fan)) throw new FanctlException("die Grafikkarte verlässt den Handbetrieb nicht");
        }
    }
}
