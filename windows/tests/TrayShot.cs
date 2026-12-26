// Draws the popup and the tray icons into PNG files, without showing a window.
// Usage: trayshot.exe OUTPUT_FOLDER

using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;

namespace Fanctl
{
    static class TrayShot
    {
        const string State = "{\"profile\":\"quiet\",\"mode\":\"MODE\",\"boost_left\":24,\"dry\":false,\"profiles\":["
            + "{\"id\":\"standard\",\"label\":\"Ausgewogen\",\"desc\":\"Alltag: leise im Leerlauf, kühlt unter Last schnell\",\"icon\":\"speedometer-symbolic\"},"
            + "{\"id\":\"quiet\",\"label\":\"Leise\",\"desc\":\"Büro, Filme, Nacht: flüsterleise, kurze Lastspitzen werden ignoriert\",\"icon\":\"audio-volume-low-symbolic\"},"
            + "{\"id\":\"gaming\",\"label\":\"Gaming\",\"desc\":\"Grafiklast: Grafikkarte und Gehäuse stark gekühlt, CPU mäßig\",\"icon\":\"applications-games-symbolic\"},"
            + "{\"id\":\"fullload\",\"label\":\"CPU-Volllast\",\"desc\":\"Rendern, Umwandeln, Kompilieren: CPU kräftig kühlen, Gehäuse zieht mit\",\"icon\":\"temperature-warm-symbolic\"},"
            + "{\"id\":\"max\",\"label\":\"Maximum\",\"desc\":\"Alle Lüfter dauerhaft 100 % (Benchmarks, Hitzewelle, Staub ausblasen)\",\"icon\":\"arrow-up-double-symbolic\"},"
            + "{\"id\":\"eigen\",\"label\":\"Eigenes\",\"desc\":\"\",\"icon\":\"fan-symbolic\"}],"
            + "\"sensors\":[{\"name\":\"cpu\",\"temp\":45.3,\"crit\":92},{\"name\":\"gpu\",\"temp\":81.0,\"crit\":87},{\"name\":\"nvme\",\"temp\":41.0,\"crit\":76},{\"name\":\"vrm\",\"temp\":null,\"crit\":105},{\"name\":\"pch\",\"temp\":52.0,\"crit\":90},{\"name\":\"board\",\"temp\":38.0,\"crit\":70}],"
            + "\"fans\":[{\"name\":\"cpu\",\"pct\":20,\"target\":20,\"feedback\":812,\"unit\":\"RPM\",\"manual\":false,\"released\":false},{\"name\":\"sys1\",\"pct\":30,\"target\":30,\"feedback\":513,\"unit\":\"RPM\",\"manual\":false,\"released\":true},{\"name\":\"gpu\",\"pct\":41,\"target\":41,\"feedback\":41,\"unit\":\"%\",\"manual\":false,\"released\":false}],"
            + "\"automation\":true,\"manual_profile\":\"standard\",\"auto_rule\":1,\"auto_reason\":\"23:00–07:00\",\"rules\":["
            + "{\"kind\":\"program\",\"pattern\":\"@steam\",\"from\":\"\",\"to\":\"\",\"days\":\"\",\"profile\":\"gaming\",\"text\":\"\"},{\"kind\":\"time\",\"pattern\":\"\",\"from\":\"23:00\",\"to\":\"07:00\",\"days\":\"\",\"profile\":\"quiet\",\"text\":\"\"}]}\n";

        static void Shot(string file, Look look, string mode, bool rules, bool add, int kind, bool connected)
        {
            using (Popup p = new Popup(delegate { }, delegate { }))
            {
                p.L = look;
                p.S = connected ? new Snapshot(State.Replace("MODE", mode)) : null;
                p.Err = connected ? "" : "Der Dienst fanctl läuft nicht oder ist nicht erreichbar. Die Lüfter regelt solange das BIOS bzw. der Grafiktreiber.";
                p.RulesOpen = rules; p.Adding = add; p.Kind = kind;
                p.CmdErr = kind == 1 ? "ungültiger Programmname '*'" : "";
                p.Relayout();
                p.Relayout();
                using (Bitmap b = new Bitmap(p.Width, p.Height)) { p.DrawToBitmap(b, new Rectangle(0, 0, p.Width, p.Height)); b.Save(file, ImageFormat.Png); }
            }
        }

        [STAThread]
        static void Main(string[] args)
        {
            string d = args[0];
            Shot(Path.Combine(d, "1-dark.png"), Look.DarkLook, "auto", false, false, 0, true);
            Shot(Path.Combine(d, "2-light-rules.png"), Look.LightLook, "boost", true, false, 0, true);
            Shot(Path.Combine(d, "3-dark-add-time.png"), Look.DarkLook, "manual", true, true, 0, true);
            Shot(Path.Combine(d, "4-dark-add-prog.png"), Look.DarkLook, "critical", true, true, 1, true);
            Shot(Path.Combine(d, "5-offline.png"), Look.DarkLook, "auto", false, false, 0, false);
            using (Bitmap b = new Bitmap(420, 60))
            {
                using (Graphics g = Graphics.FromImage(b))
                {
                    g.Clear(Color.FromArgb(32, 32, 32));
                    string[] t = { "45", "71", "99", "100", null, "45", "93" };
                    for (int i = 0; i < t.Length; i++)
                        for (int k = 0; k < 2; k++)
                            using (Icon ic = Look.TrayIcon(t[i], i == 5 ? Look.DarkLook.Yellow : i == 6 ? Look.DarkLook.Red : Color.White, new Size(16 + k * 16, 16 + k * 16)))
                                g.DrawIcon(ic, 10 + i * 58 + k * 20, 10);
                }
                b.Save(Path.Combine(d, "6-icons.png"), ImageFormat.Png);
            }
        }
    }
}
