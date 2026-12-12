using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace PCaJour
{
    /// Un événement du journal, réduit à ce qui sert au diagnostic.
    public class Ev
    {
        public DateTime Time; public string Provider; public int Id;
        public Ev(DateTime time, string provider, int id) { Time = time; Provider = provider; Id = id; }
    }

    /// Un arrêt forcé : le redémarrage qui a suivi, et le dernier signe de vie de Windows avant.
    public class Stop
    {
        public DateTime Boot, LastAlive; public bool Button;
        public Stop(DateTime boot, DateTime lastAlive, bool button) { Boot = boot; LastAlive = lastAlive; Button = button; }
    }

    /// PC qui se fige : relie chaque arrêt forcé à ce que Windows a noté juste avant.
    public static class Freeze
    {
        public const int MinutesBefore = 20;

        static readonly Regex Storage = new Regex(@"^(disk|storport|stornvme|storahci|secnvme|nvme\w*|iaStor\w*|iaVROC\w*|vmd\w*|amd_sata|amdsata|amdxata|rcraid|rcbottom)$", RegexOptions.IgnoreCase);
        static readonly Regex Gpu = new Regex(@"^(nvlddmkm|amdkmdag|amdwddmg|atikmdag|igfx\w*|igdkmd\w*)$", RegexOptions.IgnoreCase);

        /// "disk" (ne répond plus ou erreur), "gpu", "hw", ou null si l'événement ne dit rien d'un blocage.
        public static string Kind(Ev e)
        {
            string p = e.Provider ?? "";
            if (Storage.IsMatch(p) && (e.Id == 129 || e.Id == 153 || e.Id == 51 || e.Id == 7 || e.Id == 11 || e.Id == 157)) return "disk";
            if (p.Equals("Ntfs", StringComparison.OrdinalIgnoreCase) && (e.Id == 55 || e.Id == 140)) return "disk";
            if (p.Equals("Display", StringComparison.OrdinalIgnoreCase) && e.Id == 4101) return "gpu";
            if (Gpu.IsMatch(p)) return "gpu";
            if (p.Equals("Microsoft-Windows-WHEA-Logger", StringComparison.OrdinalIgnoreCase)) return "hw";
            return null;
        }

        public class Report
        {
            public int Count, Button, Disk, Gpu, Hw, Silent;
            public DateTime Last;
            public string Cause;   // "disk", "gpu", "hw" ou "silent"
        }

        public static Report Diagnose(List<Stop> stops, List<Ev> evs)
        {
            var r = new Report { Count = stops.Count };
            foreach (var s in stops)
            {
                if (s.Button) r.Button++;
                if (s.Boot > r.Last) r.Last = s.Boot;
                // ce qui a été noté dans les minutes avant le dernier signe de vie, et jusqu'au redémarrage
                var from = s.LastAlive.AddMinutes(-MinutesBefore);
                var kinds = evs.Where(e => e.Time >= from && e.Time < s.Boot).Select(Kind).Where(k => k != null).Distinct().ToList();
                if (kinds.Contains("disk")) r.Disk++;
                if (kinds.Contains("gpu")) r.Gpu++;
                if (kinds.Contains("hw")) r.Hw++;
                if (kinds.Count == 0) r.Silent++;
            }
            int best = Math.Max(r.Disk, Math.Max(r.Gpu, r.Hw));
            r.Cause = best == 0 ? "silent" : r.Disk == best ? "disk" : r.Gpu == best ? "gpu" : "hw";
            return r;
        }

        static string Times(int n, int total) { return total == 1 ? "ce blocage" : n == total ? "chacun de ces " + total + " blocages" : n + " de ces " + total + " blocages"; }

        public const string Help =
            "Pendant le prochain blocage, avant d'éteindre :\n\n" +
            "1. Appuie sur Verr Num. Si le voyant du clavier change encore, Windows vit toujours : c'est le disque ou la carte graphique. S'il ne change plus : mémoire, processeur ou alimentation.\n\n" +
            "2. Appuie sur Win + Ctrl + Maj + B. Si l'image revient, c'est le pilote de la carte graphique.\n\n" +
            "3. Regarde le voyant du disque sur la tour : allumé fixe ou complètement éteint, c'est le disque.\n\n" +
            "Ensuite, une chose à la fois, quelques jours chacune :\n\n" +
            "- Sauvegarde ce qui compte, par précaution.\n" +
            "- Mets à jour le firmware du SSD avec l'outil du fabricant (section Disques).\n" +
            "- Options d'alimentation, PCI Express, « Gestion de l'alimentation de l'état de liaison » : Désactivé.\n" +
            "- Désactive EXPO / XMP dans le BIOS, puis lance « Diagnostic de mémoire Windows ».\n" +
            "- Réinstalle le pilote graphique.\n" +
            "- Sur un disque SATA : change le câble.";

        public static Item ToItem(Report r, int days)
        {
            string when = r.Count + " fois en " + days + " jours, la dernière le " + r.Last.ToString("dd/MM 'à' HH'h'mm");
            string button = r.Button == 0 ? "" : r.Button == r.Count ? " (au bouton de la tour)" : " (dont " + r.Button + " au bouton de la tour)";
            string head = "Le PC a dû être éteint de force " + when + button + ". ";
            string body;
            switch (r.Cause)
            {
                case "disk":
                    body = "Juste avant " + Times(r.Disk, r.Count) + ", un disque a cessé de répondre : c'est la cause la plus probable. Windows attend le disque, l'image se fige et seule la souris bouge. Sauvegarde ce qui compte, mets à jour le firmware du SSD, puis suis « Comment faire ».";
                    break;
                case "gpu":
                    body = "Juste avant " + Times(r.Gpu, r.Count) + ", le pilote de la carte graphique a planté. Réinstalle-le proprement, retire tout overclock de la carte et surveille sa température.";
                    break;
                case "hw":
                    body = "Juste avant " + Times(r.Hw, r.Count) + ", le processeur ou la mémoire a signalé une erreur. Désactive EXPO / XMP et tout overclock, puis teste la mémoire.";
                    break;
                default:
                    body = "Windows n'a rien noté juste avant. C'est typique d'un disque système qui se fige (Windows ne peut plus rien écrire, même son journal) ou d'une mémoire instable. Si c'était une coupure de courant, ignore cette ligne. Sinon, « Comment faire » donne les tests à faire pendant le prochain blocage.";
                    break;
            }
            return new Item(Sections.Health, r.Count > 1 ? "PC qui se fige ou s'éteint" : "Arrêt brutal", r.Cause == "silent" && r.Count < 2 ? St.Check : St.Tune, head + body)
                .Link("Observateur", "eventvwr.msc").WithHelp(Help);
        }

        // ---------- lecture du journal ----------

        /// Arrêts sans arrêt normal qui ne sont pas des écrans bleus (Kernel-Power 41, code d'erreur 0).
        public static List<Stop> ReadStops(int days)
        {
            var res = new List<Stop>();
            var q = new EventLogQuery("System", PathType.LogName,
                "*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41 and TimeCreated[timediff(@SystemTime) <= " + (days * 86400000L) + "]]]");
            using (var r = new EventLogReader(q))
            {
                EventRecord e;
                while ((e = r.ReadEvent()) != null)
                {
                    if (e.TimeCreated == null) continue;
                    long code = 0, button = 0;
                    try { code = Convert.ToInt64(e.Properties[0].Value); } catch { }
                    try { button = Convert.ToInt64(e.Properties[6].Value); } catch { }   // PowerButtonTimestamp : bouton maintenu
                    if (code != 0) continue;
                    var boot = e.TimeCreated.Value;
                    res.Add(new Stop(boot, LastAlive(boot), button != 0));
                }
            }
            return res;
        }

        /// Dernier événement écrit avant ce redémarrage : le dernier moment où Windows marchait encore.
        static DateTime LastAlive(DateTime boot)
        {
            try
            {
                string to = boot.AddSeconds(-90).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                string from = boot.AddDays(-3).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                var q = new EventLogQuery("System", PathType.LogName, "*[System[TimeCreated[@SystemTime >= '" + from + "' and @SystemTime <= '" + to + "']]]") { ReverseDirection = true };
                using (var r = new EventLogReader(q))
                {
                    var e = r.ReadEvent();
                    if (e != null && e.TimeCreated != null) return e.TimeCreated.Value;
                }
            }
            catch { }
            return boot.AddMinutes(-1);
        }

        public static List<Ev> ReadSigns(int days)
        {
            var res = new List<Ev>();
            var q = new EventLogQuery("System", PathType.LogName, "*[System[(Level=1 or Level=2 or Level=3) and TimeCreated[timediff(@SystemTime) <= " + (days * 86400000L) + "]]]");
            using (var r = new EventLogReader(q))
            {
                EventRecord e;
                while ((e = r.ReadEvent()) != null)
                {
                    if (e.TimeCreated == null) continue;
                    var ev = new Ev(e.TimeCreated.Value, e.ProviderName, e.Id);
                    if (Kind(ev) != null) res.Add(ev);
                }
            }
            return res;
        }

        // ---------- test sans fenêtre ----------
        public static void Test(string report)
        {
            var lines = new List<string>(); int ok = 0, ko = 0;
            Action<bool, string> check = (c, n) => { if (c) ok++; else ko++; lines.Add((c ? "OK    " : "ÉCHEC ") + n); };
            var t = new DateTime(2026, 12, 10, 21, 0, 0);

            check(Kind(new Ev(t, "stornvme", 129)) == "disk" && Kind(new Ev(t, "storahci", 129)) == "disk" && Kind(new Ev(t, "iaStorAC", 129)) == "disk" && Kind(new Ev(t, "disk", 153)) == "disk" && Kind(new Ev(t, "Ntfs", 55)) == "disk", "un disque qui ne répond plus est reconnu");
            check(Kind(new Ev(t, "nvlddmkm", 153)) == "gpu" && Kind(new Ev(t, "Display", 4101)) == "gpu" && Kind(new Ev(t, "amdkmdag", 4)) == "gpu", "un plantage du pilote graphique est reconnu");
            check(Kind(new Ev(t, "Microsoft-Windows-WHEA-Logger", 19)) == "hw", "une erreur matérielle est reconnue");
            check(Kind(new Ev(t, "disk", 2)) == null && Kind(new Ev(t, "Service Control Manager", 7000)) == null && Kind(new Ev(t, "Display", 1)) == null, "les autres événements sont ignorés");

            var stops = new List<Stop> { new Stop(t, t.AddMinutes(-6), true), new Stop(t.AddDays(1), t.AddDays(1).AddMinutes(-3), true), new Stop(t.AddDays(2), t.AddDays(2).AddMinutes(-9), false) };
            var evs = new List<Ev> {
                new Ev(t.AddMinutes(-8), "stornvme", 129),                    // avant le blocage 1
                new Ev(t.AddDays(1).AddMinutes(-15), "stornvme", 129),        // avant le blocage 2
                new Ev(t.AddDays(1).AddHours(-5), "nvlddmkm", 153),           // trop tôt : ne compte pas
                new Ev(t.AddDays(2).AddMinutes(5), "disk", 153) };            // après le redémarrage : ne compte pas
            var r = Diagnose(stops, evs);
            check(r.Count == 3 && r.Button == 2 && r.Disk == 2 && r.Gpu == 0 && r.Silent == 1 && r.Cause == "disk" && r.Last == t.AddDays(2), "le disque est désigné quand il a lâché avant 2 blocages sur 3");
            var it = ToItem(r, 14);
            check(it.Status == St.Tune && it.Detail.Contains("3 fois en 14 jours") && it.Detail.Contains("dont 2 au bouton") && it.Detail.Contains("2 de ces 3 blocages") && it.Detail.Contains("disque a cessé de répondre") && it.Help != null, "le texte dit combien de fois et pourquoi");

            var r2 = Diagnose(stops, new List<Ev>());
            var it2 = ToItem(r2, 14);
            check(r2.Cause == "silent" && r2.Silent == 3 && it2.Status == St.Tune && it2.Detail.Contains("n'a rien noté"), "sans trace, il le dit et renvoie aux tests à faire");

            var r3 = Diagnose(new List<Stop> { stops[0] }, new List<Ev> { new Ev(t.AddMinutes(-7), "Display", 4101) });
            check(r3.Cause == "gpu" && ToItem(r3, 14).Detail.Contains("ce blocage") && ToItem(r3, 14).Detail.Contains("carte graphique"), "un seul blocage avec plantage graphique");
            var one = ToItem(Diagnose(new List<Stop> { stops[2] }, new List<Ev>()), 14);
            check(one.Status == St.Check && one.Title == "Arrêt brutal" && !one.Detail.Contains("bouton"), "un seul arrêt sans trace reste une simple vérification");
            var r4 = Diagnose(stops, new List<Ev> { new Ev(t.AddMinutes(-7), "Microsoft-Windows-WHEA-Logger", 18) });
            check(r4.Cause == "hw" && r4.Hw == 1 && r4.Silent == 2, "une erreur matérielle avant un blocage est retenue");

            lines.Add(ok + "/" + (ok + ko));
            File.WriteAllLines(report, lines);
        }
    }
}
