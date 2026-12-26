// Hardware access. Linux offers all of this as files under /sys/class/hwmon; Windows has
// nothing comparable, so this file provides the same chips under the same names:
//
//   nct6687   Nuvoton NCT6687D on the mainboard (temperatures, RPM, PWM)  via PawnIO "LpcIO"
//   coretemp  Intel CPU temperature sensors (MSR)                         via PawnIO "IntelMSR"
//   nvme      NVMe drive temperature                                      via Windows itself
//
// PawnIO (https://pawnio.eu) is the signed kernel driver that LibreHardwareMonitor and
// FanControl use as well. Its modules only allow the few ports and registers needed here.
//
// Register addresses and the configuration handshake follow the Linux driver nct6687d
// (https://github.com/Fred78290/nct6687d) that the original fanctl runs on.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Fanctl
{
    // ───────────────────────────── PawnIO ─────────────────────────────

    static class Native
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr templ);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] i, int il, byte[] o, int ol, out int ret, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetLogicalProcessorInformation(byte[] buf, ref int len);
        [DllImport("kernel32.dll")]
        public static extern IntPtr GetCurrentThread();
        [DllImport("kernel32.dll")]
        public static extern UIntPtr SetThreadAffinityMask(IntPtr thread, UIntPtr mask);
    }

    /// One loaded PawnIO module.
    sealed class PawnIo : IDisposable
    {
        const uint LoadBinary = (41394u << 16) | (0x821 << 2);
        const uint ExecuteFn = (41394u << 16) | (0x841 << 2);
        const int NameLen = 32;
        readonly SafeFileHandle h;

        public PawnIo(string module)
        {
            int e;
            do
            {
                h = Native.CreateFile(@"\\?\GLOBALROOT\Device\PawnIO", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                e = h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
            } while ((e == 2 || e == 3) && Program.RetryAtBoot());
            if (e != 0)
            {
                if (e == 5) throw new FanctlException("kein Zugriff auf PawnIO (Administratorrechte nötig)");
                if (e == 2 || e == 3) throw new FanctlException("der Treiber PawnIO ist nicht installiert oder nicht gestartet");
                throw new FanctlException("PawnIO: " + new Win32Exception(e).Message);
            }
            byte[] bin;
            string path = Path.Combine(Paths.App, module);
            try { bin = File.ReadAllBytes(path); }
            catch (IOException x) { h.Dispose(); throw new FanctlException(path + ": " + x.Message); }
            int n;
            if (!Native.DeviceIoControl(h, LoadBinary, bin, bin.Length, null, 0, out n, IntPtr.Zero))
            {
                e = Marshal.GetLastWin32Error();
                h.Dispose();
                throw new FanctlException("PawnIO lädt " + module + " nicht: " + new Win32Exception(e).Message);
            }
        }

        public ulong Exec(string fn, params ulong[] input)
        {
            byte[] i = new byte[NameLen + input.Length * 8], o = new byte[8];
            Encoding.ASCII.GetBytes(fn, 0, fn.Length, i, 0);
            Buffer.BlockCopy(input, 0, i, NameLen, input.Length * 8);
            bool read = fn.EndsWith("inb", StringComparison.Ordinal) || fn.EndsWith("_msr", StringComparison.Ordinal);
            int n;
            if (!Native.DeviceIoControl(h, ExecuteFn, i, i.Length, o, read ? 8 : 0, out n, IntPtr.Zero))
                throw new FanctlException("PawnIO " + fn + ": " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
            return BitConverter.ToUInt64(o, 0);
        }

        public void Dispose() { h.Dispose(); }
    }

    /// I/O ports as the LpcIO module offers them. An interface, so the tests can put a simulated chip behind it.
    public interface IPorts
    {
        void Select(int slot);
        void FindBars();
        byte In(int port);
        void Out(int port, int val);
    }

    sealed class PawnPorts : IPorts
    {
        readonly PawnIo io = new PawnIo("LpcIO.bin");
        public void Select(int slot) { io.Exec("ioctl_select_slot", (ulong)slot); }
        public void FindBars() { io.Exec("ioctl_find_bars"); }
        public byte In(int port) { return (byte)io.Exec("ioctl_pio_inb", (ulong)port); }
        public void Out(int port, int val) { io.Exec("ioctl_pio_outb", (ulong)port, (ulong)(val & 0xff)); }
    }

    // ───────────────────────────── Chips ─────────────────────────────

    public abstract class Chip
    {
        public string Name, Where = "";
        public abstract int TempCount { get; }
        public abstract string TempLabel(int n);
        /// °C; throws FanctlException if there is no valid value
        public abstract double ReadTemp(int n);
        public virtual int FanCount { get { return 0; } }
        public virtual string FanLabel(int n) { return "fan" + n; }
    }

    /// CPU package and core temperatures, like the Linux driver coretemp.
    sealed class CoreTemp : Chip
    {
        readonly PawnIo msr = new PawnIo("IntelMSR.bin");
        readonly int tjMax;

        public CoreTemp()
        {
            Name = "coretemp";
            tjMax = (int)(msr.Exec("ioctl_read_msr", 0x1A2) >> 16) & 0xff;
            if (tjMax < 60 || tjMax > 125) throw new FanctlException("CPU meldet keine gültige Höchsttemperatur (" + tjMax + ")");
            // SYSTEM_LOGICAL_PROCESSOR_INFORMATION: 32 bytes each; mask, relationship (0 = core)
            int len = 0;
            Native.GetLogicalProcessorInformation(null, ref len);
            byte[] b = new byte[len];
            if (Native.GetLogicalProcessorInformation(b, ref len))
                for (int o = 0; o + 32 <= len; o += 32)
                    if (BitConverter.ToInt32(b, o + 8) == 0) cores.Add(BitConverter.ToUInt64(b, o));
            Where = "Tjmax " + tjMax + " °C";
        }
        readonly List<ulong> cores = new List<ulong>(); // logical processors of each core
        public override int TempCount { get { return 1 + cores.Count; } }
        public override string TempLabel(int n) { return n == 1 ? "Package id 0" : "Core " + (n - 2); }

        public override double ReadTemp(int n)
        {
            ulong v;
            if (n == 1) v = msr.Exec("ioctl_read_msr", 0x1B1); // IA32_PACKAGE_THERM_STATUS
            else
            {
                IntPtr t = Native.GetCurrentThread();
                UIntPtr old = Native.SetThreadAffinityMask(t, new UIntPtr(cores[n - 2]));
                try { v = msr.Exec("ioctl_read_msr", 0x19C); } // IA32_THERM_STATUS of this core
                finally { if (old != UIntPtr.Zero) Native.SetThreadAffinityMask(t, old); }
                if ((v & 0x80000000) == 0) throw new FanctlException("CPU-Kern liefert keinen gültigen Wert");
            }
            return tjMax - (int)((v >> 16) & 0x7f);
        }
    }

    /// NVMe drive, like the Linux driver nvme. Windows answers this query without admin rights.
    sealed class Nvme : Chip
    {
        const uint QueryProperty = 0x2D1400; // IOCTL_STORAGE_QUERY_PROPERTY
        readonly SafeFileHandle h;
        readonly byte[] query = new byte[12], buf = new byte[1024];
        readonly int count;

        Nvme(SafeFileHandle handle, int disk)
        {
            h = handle;
            Name = "nvme";
            Where = "PhysicalDrive" + disk;
            BitConverter.GetBytes(51).CopyTo(query, 0); // StorageAdapterTemperatureProperty
            count = Query();
        }

        int Query()
        {
            int n;
            if (!Native.DeviceIoControl(h, QueryProperty, query, query.Length, buf, buf.Length, out n, IntPtr.Zero))
                throw new FanctlException("SSD antwortet nicht: " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
            int c = BitConverter.ToUInt16(buf, 12);
            if (c == 0 || 24 + c * 16 > n) throw new FanctlException("SSD liefert keine Temperatur");
            return c;
        }

        public override int TempCount { get { return count; } }
        public override string TempLabel(int n) { return n == 1 ? "Composite" : "Sensor " + (n - 1); }
        public override double ReadTemp(int n)
        {
            if (n > Query()) throw new FanctlException("SSD-Sensor " + n + " fehlt");
            int t = BitConverter.ToInt16(buf, 24 + (n - 1) * 16 + 2);
            if (t < -40 || t > 150) throw new FanctlException("SSD liefert keinen gültigen Wert (" + t + ")");
            return t;
        }

        public static void Find(List<Chip> into)
        {
            for (int d = 0; d < 16; d++)
            {
                SafeFileHandle f = Native.CreateFile(@"\\.\PhysicalDrive" + d, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                bool keep = false;
                if (!f.IsInvalid)
                {
                    byte[] o = new byte[1024];
                    int n;
                    // StorageDeviceProperty; BusType at offset 28, 17 = NVMe
                    if (Native.DeviceIoControl(f, QueryProperty, new byte[12], 12, o, o.Length, out n, IntPtr.Zero) && n >= 32 && BitConverter.ToInt32(o, 28) == 17)
                    {
                        try { into.Add(new Nvme(f, d)); keep = true; }
                        catch (FanctlException) { }
                    }
                }
                if (!keep) f.Dispose();
            }
        }
    }

    /// Nuvoton NCT6687D: an embedded controller (EC) with its own register space.
    public sealed class Nct6687 : Chip
    {
        const int RegTemp = 0x100, RegRpm = 0x140, RegDuty = 0x160, RegHwmCfg = 0x180;
        const int RegMode = 0xA00;    // bit N = fan N under manual control
        const int RegCommand = 0xA01; // 0x80 = request configuration, 0x40 = done
        const int RegTarget = 0xA28;  // manual duty of fan N
        const int RegStatus = 0xCF8;
        const int CfgPhase = 1 << 3, CfgInvalid = 1 << 4, CfgCheckDone = 1 << 5, CfgLock = 1 << 6;
        const int Channels = 8;

        /// Longest wait for the chip to accept a change, in seconds (the tests shorten it)
        public static double Patience = 1;

        /// CPU fan (1) and pump (2) never run below this, whatever config or command says.
        public const int HardFloorPct = 20;

        static readonly string[] Labels = { "CPU", "System", "VRM MOS", "PCH", "CPU Socket", "PCIe x1", "M2_1" };
        static readonly string[] FanLabels = { "CPU Fan", "Pump Fan", "System Fan #1", "System Fan #2", "System Fan #3", "System Fan #4", "System Fan #5", "System Fan #6" };

        readonly IPorts io;
        readonly int ec; // EC port 1: page, index, data
        readonly Mutex bus;

        public Nct6687(IPorts ports, bool useBusMutex)
        {
            io = ports;
            Name = "nct6687";
            if (useBusMutex) bus = OpenBusMutex();
            using (Lock())
            {
                for (int slot = 0; slot < 2 && ec == 0; slot++) ec = Detect(slot);
                if (ec == 0) throw new FanctlException("kein Nuvoton NCT6687D gefunden");
                if ((Read(RegHwmCfg) & 0x80) == 0) throw new FanctlException("die Überwachung des NCT6687D ist ausgeschaltet");
            }
            Where = "Port 0x" + (ec - 4).ToString("X");
        }

        /// The mutex all well-behaved monitoring tools use for this bus.
        static Mutex OpenBusMutex()
        {
            const string name = @"Global\Access_ISABUS.HTP.Method";
            try
            {
                MutexSecurity s = new MutexSecurity();
                s.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), MutexRights.FullControl, AccessControlType.Allow));
                bool created;
                return new Mutex(false, name, out created, s);
            }
            catch (UnauthorizedAccessException) { return Mutex.OpenExisting(name, MutexRights.Synchronize | MutexRights.Modify); }
        }

        struct Held : IDisposable
        {
            public Mutex M;
            public void Dispose() { if (M != null) M.ReleaseMutex(); }
        }

        Held Lock()
        {
            if (bus == null) return new Held();
            try { if (!bus.WaitOne(1000)) throw new FanctlException("ein anderes Programm blockiert den Zugriff auf das Mainboard"); }
            catch (AbandonedMutexException) { }
            return new Held { M = bus };
        }

        int Detect(int slot)
        {
            int reg = slot == 0 ? 0x2E : 0x4E;
            io.Select(slot);
            io.Out(reg, 0x87);
            io.Out(reg, 0x87);
            try
            {
                int id = (Sio(reg, 0x20) << 8) | Sio(reg, 0x21);
                if ((id & 0xFFF0) != 0xD590) return 0;
                io.FindBars();
                io.Out(reg, 0x07); io.Out(reg + 1, 0x0B); // logical device: hardware monitor
                int a = (Sio(reg, 0x60) << 8) | Sio(reg, 0x61);
                Thread.Sleep(1);
                int b = (Sio(reg, 0x60) << 8) | Sio(reg, 0x61);
                if ((a & 7) == 5) { a &= 0xFFF8; b &= 0xFFF8; }
                if (a != b || a < 0x100 || (a & 0xF007) != 0) throw new FanctlException("NCT6687D meldet eine ungültige Adresse (0x" + a.ToString("X") + ")");
                if ((Sio(reg, 0x30) & 1) == 0) throw new FanctlException("die Überwachung des NCT6687D ist im BIOS abgeschaltet");
                return a + 4;
            }
            finally { io.Out(reg, 0xAA); }
        }

        int Sio(int reg, int index) { io.Out(reg, index); return io.In(reg + 1); }

        void Page(int addr)
        {
            // 0xFF = nobody is in the middle of an access
            for (int i = 0; io.In(ec) != 0xFF; i++)
            {
                if (i >= 20) { io.Out(ec, 0xFF); break; }
                Thread.Sleep(1);
            }
            io.Out(ec, addr >> 8);
            io.Out(ec + 1, addr & 0xFF);
        }
        int Read(int addr)
        {
            Page(addr);
            int v = io.In(ec + 2);
            io.Out(ec, 0xFF);
            return v;
        }
        void Write(int addr, int v)
        {
            Page(addr);
            io.Out(ec + 2, v);
            io.Out(ec, 0xFF);
        }

        // ── Reading ──

        public override int TempCount { get { return Labels.Length; } }
        public override string TempLabel(int n) { return Labels[n - 1]; }
        public override double ReadTemp(int n)
        {
            if (n < 1 || n > Labels.Length) throw new FanctlException("temp" + n + " gibt es nicht");
            int hi, lo;
            using (Lock()) { hi = (sbyte)Read(RegTemp + (n - 1) * 2); lo = Read(RegTemp + (n - 1) * 2 + 1); }
            double t = hi + ((lo & 0x80) != 0 ? 0.5 : 0);
            // -1.0 °C … = 0xFF.. is what a chip that no longer answers returns
            if (hi == -1 || hi < -40 || hi > 125) throw new FanctlException("NCT6687D liefert keinen gültigen Wert (" + hi + ")");
            return t;
        }

        public override int FanCount { get { return Channels; } }
        public override string FanLabel(int n) { return FanLabels[n - 1]; }
        static void Check(int n) { if (n < 1 || n > Channels) throw new FanctlException("diesen Lüfterkanal gibt es nicht: " + n); }

        public int Rpm(int n)
        {
            Check(n);
            using (Lock())
            {
                int v = (Read(RegRpm + (n - 1) * 2) << 8) | Read(RegRpm + (n - 1) * 2 + 1);
                if (v == 0xFFFF) throw new FanctlException("NCT6687D antwortet nicht");
                return v;
            }
        }
        /// Duty the chip puts out right now (0–255), whoever is in control
        public int Duty(int n) { Check(n); using (Lock()) return Read(RegDuty + n - 1); }
        public bool Manual(int n) { Check(n); using (Lock()) return (Read(RegMode) & (1 << (n - 1))) != 0; }
        /// Manual duty register; only meaningful for handing the fan back unchanged
        public int Target(int n) { Check(n); using (Lock()) return Read(RegTarget + n - 1); }

        public string Firmware()
        {
            using (Lock())
                return "EC-Firmware " + Read(0x608) + "." + Read(0x609) + " (" + Read(0x606).ToString("00") + "." + Read(0x605).ToString("00") + "." + Read(0x604).ToString("00") + ")";
        }

        // ── Writing ──

        bool Wait(Predicate<int> ok, int reg)
        {
            double end = Clock.Now + Patience;
            while (true)
            {
                if (ok(Read(reg))) return true;
                if (Clock.Now > end) return false;
                Thread.Sleep(1);
            }
        }

        void Begin()
        {
            int s = Read(RegStatus);
            if ((s & CfgLock) == 0 && (s & CfgPhase) != 0) return; // already open
            if (!Wait(delegate(int v) { return (v & CfgPhase) == 0; }, RegStatus) || !Wait(delegate(int v) { return (v & 0x80) == 0; }, RegCommand))
                throw new FanctlException("NCT6687D ist beschäftigt");
            Write(RegCommand, 0x80);
            if (!Wait(delegate(int v) { return (v & CfgLock) == 0 && (v & CfgPhase) != 0; }, RegStatus))
                throw new FanctlException("NCT6687D gibt die Lüftereinstellung nicht frei");
        }

        void Finish()
        {
            Write(RegCommand, 0x40);
            if (!Wait(delegate(int v) { return (v & CfgCheckDone) != 0; }, RegStatus)) throw new FanctlException("NCT6687D bestätigt die Lüftereinstellung nicht");
            int s = Read(RegStatus);
            if ((s & CfgInvalid) != 0) throw new FanctlException("NCT6687D lehnt die Lüftereinstellung ab");
            if ((s & CfgLock) == 0) throw new FanctlException("NCT6687D hat die Lüftereinstellung nicht übernommen");
        }

        void SetMode(int n, bool manual)
        {
            int m = Read(RegMode), bit = 1 << (n - 1);
            int want = manual ? m | bit : m & ~bit;
            if (want != m) Write(RegMode, want);
        }

        void SetTarget(int n, int v)
        {
            if (Read(RegTarget + n - 1) == v) return;
            Write(RegTarget + n - 1, v);
            if (Read(RegTarget + n - 1) != v) throw new FanctlException("NCT6687D übernimmt den Wert nicht (pwm" + n + ")");
        }

        /// Take manual control of a fan at duty v (0–255).
        public void Set(int n, int v)
        {
            Check(n);
            int floor = n <= 2 ? (int)Math.Round(HardFloorPct * 2.55) : 0;
            v = Math.Min(Math.Max(v, floor), 255);
            using (Lock())
            {
                Begin();
                try { SetMode(n, true); SetTarget(n, v); }
                finally { Finish(); }
                if ((Read(RegMode) & (1 << (n - 1))) == 0) throw new FanctlException("NCT6687D bleibt in der BIOS-Automatik (pwm" + n + ")");
            }
        }

        /// Hand a fan back to the BIOS automatic. The mode bit is what counts: it is cleared even
        /// if writing the old duty back fails.
        public void Release(int n, int origTarget)
        {
            Check(n);
            using (Lock())
            {
                try { Begin(); try { SetTarget(n, origTarget); } finally { Finish(); } }
                catch (FanctlException e) { Log.Line("pwm" + n + ": alter Wert nicht zurückgeschrieben: " + e.Message); }
                SetMode(n, false);
                if ((Read(RegMode) & (1 << (n - 1))) == 0) return;
                Begin(); // some firmware may only accept the mode bit during configuration
                try { SetMode(n, false); } finally { Finish(); }
                if ((Read(RegMode) & (1 << (n - 1))) != 0) throw new FanctlException("NCT6687D verlässt den Handbetrieb nicht (pwm" + n + ")");
            }
        }
    }

    // ───────────────────────────── Lookup ─────────────────────────────

    public static class Hwmon
    {
        static List<Chip> chips;
        public static readonly List<string> Problems = new List<string>();

        static void Try(string name, Func<Chip> open)
        {
            try { chips.Add(open()); }
            catch (FanctlException e) { Problems.Add(name + ": " + e.Message); }
        }

        /// All chips found; opened once and kept open.
        public static List<Chip> Chips()
        {
            if (chips != null) return chips;
            chips = new List<Chip>();
            Try("coretemp", delegate { return new CoreTemp(); });
            Try("nct6687", delegate { return new Nct6687(new PawnPorts(), true); });
            Nvme.Find(chips);
            return chips;
        }

        /// For tests: use these chips instead of the real ones.
        public static void Replace(List<Chip> fake) { chips = fake; Problems.Clear(); }

        public static Chip Find(string name)
        {
            List<Chip> all = Chips();
            Chip c = all.Find(delegate(Chip x) { return x.Name == name; });
            if (c == null) c = all.Find(delegate(Chip x) { return x.Name.StartsWith(name, StringComparison.Ordinal); });
            if (c != null) return c;
            string why = Problems.Find(delegate(string p) { return p.StartsWith(name, StringComparison.Ordinal); });
            throw new FanctlException(why ?? "Chip '" + name + "' nicht gefunden (vorhanden: " + string.Join(", ", all.ConvertAll(delegate(Chip x) { return x.Name; })) + ")");
        }

        public static Nct6687 FindFanChip(string name)
        {
            Nct6687 c = Find(name) as Nct6687;
            if (c == null) throw new FanctlException("Chip '" + name + "' kann keine Lüfter steuern");
            return c;
        }

        public static int FindTemp(Chip c, string label, int? input)
        {
            if (input.HasValue)
            {
                if (input.Value < 1 || input.Value > c.TempCount) throw new FanctlException(c.Name + ": temp" + input.Value + " gibt es nicht");
                return input.Value;
            }
            List<string> avail = new List<string>();
            for (int n = 1; n <= c.TempCount; n++)
            {
                if (c.TempLabel(n) == label) return n;
                avail.Add(c.TempLabel(n));
            }
            throw new FanctlException("Sensor '" + label + "' nicht gefunden in " + c.Name + " (vorhanden: " + string.Join(", ", avail) + ")");
        }

        static string Try(Func<string> f) { try { return f(); } catch (FanctlException e) { return "? (" + e.Message + ")"; } }

        /// `fanctl detect`: show everything that can be measured or controlled.
        public static void Detect()
        {
            bool pwm = false;
            foreach (Chip chip in Chips())
            {
                Chip c = chip;
                Console.WriteLine("■ " + c.Name + "  (" + c.Where + ")");
                for (int i = 1; i <= c.TempCount; i++)
                {
                    int n = i;
                    Console.WriteLine("    temp{0,-3} {1,-22} {2}", n, c.TempLabel(n), Try(delegate { return c.ReadTemp(n).ToString("0.0") + " °C"; }));
                }
                Nct6687 f = c as Nct6687;
                if (f == null) continue;
                pwm = true;
                for (int i = 1; i <= f.FanCount; i++)
                {
                    int n = i;
                    Console.WriteLine("    fan{0,-4} {1,-22} {2}", n, f.FanLabel(n), Try(delegate { return f.Rpm(n) + " RPM"; }));
                }
                for (int i = 1; i <= f.FanCount; i++)
                {
                    int n = i;
                    Console.WriteLine("    pwm{0,-4} {1}", n, Try(delegate
                    {
                        int d = f.Duty(n);
                        return string.Format("Wert {0,-17} {1:0} %  ({2})", d, d / 2.55, f.Manual(n) ? "von Hand/fanctl" : "BIOS-Automatik");
                    }));
                }
                Console.WriteLine("    " + Try(delegate { return f.Firmware(); }));
            }
            try
            {
                Nvml nv = Nvml.Get();
                for (int g = 0; g < nv.Count; g++)
                {
                    int i = g;
                    Console.WriteLine("■ NVIDIA GPU " + i + ": " + nv.Name(i) + "  (source = \"nvml\", gpu = " + i + ")");
                    Console.WriteLine("    Temperatur             " + Try(delegate { return nv.Temp(i) + " °C"; }));
                    for (int k = 0; k < nv.Fans(i); k++)
                    {
                        int n = k;
                        Console.WriteLine("    Lüfter {0}               {1}  ({2})", n, Try(delegate { return nv.Speed(i, n) + " %"; }), nv.Manual(i, n) ? "von Hand/fanctl" : "Treiber-Automatik");
                    }
                    int lo, hi;
                    nv.MinMax(i, out lo, out hi);
                    Console.WriteLine("    erlaubter Bereich      " + lo + "–" + hi + " %");
                }
            }
            catch (FanctlException e) { Console.WriteLine("■ NVIDIA nicht verfügbar: " + e.Message); }

            foreach (string p in Problems) Console.WriteLine("\n⚠ " + p);
            if (!pwm) Console.WriteLine("\n⚠ Keine Mainboard-Lüfter gefunden. Dafür braucht es den Treiber PawnIO\n  (https://pawnio.eu) und ein als Administrator geöffnetes Terminal.");
        }
    }
}
