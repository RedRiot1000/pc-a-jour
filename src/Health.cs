using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Management;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PCaJour
{
    /// Santé du PC (journaux de Windows), antivirus, démarrage et logiciels en arrière-plan.
    public static class Health
    {
        const int Days = 14;
        static readonly string Recent = "TimeCreated[timediff(@SystemTime) <= " + (Days * 86400000L) + "]";

        static List<EventRecord> Events(string filter)
        {
            var list = new List<EventRecord>();
            var q = new EventLogQuery("System", PathType.LogName, "*[System[(" + filter + ") and " + Recent + "]]");
            using (var r = new EventLogReader(q))
            {
                EventRecord e;
                while ((e = r.ReadEvent()) != null) list.Add(e);
            }
            return list;
        }

        static string When(List<EventRecord> l)
        {
            var last = l.Max(e => e.TimeCreated ?? DateTime.MinValue);
            return l.Count + " fois en " + Days + " jours, la dernière le " + last.ToString("dd/MM 'à' HH'h'mm");
        }

        public static List<Item> Logs()
        {
            var res = new List<Item>();

            var gpu = Events("(Provider[@Name='Display'] and EventID=4101) or (Provider[@Name='nvlddmkm'] and (EventID=13 or EventID=14 or EventID=153))");
            if (gpu.Count > 0)
                res.Add(new Item(Sections.Health, "Plantages du pilote graphique", St.Tune,
                    "L'écran a noirci ou le jeu a planté " + When(gpu) + ". Réinstalle le pilote graphique et retire tout overclock de la carte.")
                    .Link("Observateur", "eventvwr.msc"));
            else
                res.Add(new Item(Sections.Health, "Pilote graphique", St.Ok, "Aucun plantage depuis " + Days + " jours."));

            var bsod = Events("Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and EventID=1001");
            if (bsod.Count > 0)
                res.Add(new Item(Sections.Health, "Écrans bleus", St.Tune,
                    "Windows a planté " + When(bsod) + ". Causes fréquentes : RAM instable (EXPO/XMP), overclock ou pilote défectueux.")
                    .Link("Observateur", "eventvwr.msc"));
            else
                res.Add(new Item(Sections.Health, "Écrans bleus", St.Ok, "Aucun depuis " + Days + " jours."));

            bool quiet = true;
            var stops = Freeze.ReadStops(Days);
            if (stops.Count > 0)
            {
                quiet = false;
                res.Add(Freeze.ToItem(Freeze.Diagnose(stops, Freeze.ReadSigns(Days)), Days));
            }

            var whea = Events("Provider[@Name='Microsoft-Windows-WHEA-Logger'] and (Level=1 or Level=2 or Level=3)");
            if (whea.Count > 0)
            {
                quiet = false;
                res.Add(new Item(Sections.Health, "Erreurs matérielles", St.Check,
                    "Le processeur ou une carte a signalé une erreur " + When(whea) + ". Sans plantage, ce n'est pas grave. Avec des plantages, teste sans EXPO/XMP et sans overclock.")
                    .Link("Observateur", "eventvwr.msc"));
            }

            // Une carte réseau qui plante fait ramer tout le PC, même si elle ne sert pas
            foreach (var g in Events("Provider[@Name='Microsoft-Windows-NDIS'] and EventID=10317").GroupBy(AdapterName))
            {
                quiet = false;
                res.Add(new Item(Sections.Health, "Carte réseau qui plante : " + g.Key, St.Tune,
                    "Elle a eu une erreur fatale " + When(g.ToList()) + ". Si tu ne t'en sers pas (le Wi-Fi alors que tu joues en câble), désactive-la dans le Gestionnaire de périphériques. Sinon, mets son pilote à jour.")
                    .Link("Gestionnaire", "devmgmt.msc"));
            }

            var models = new Dictionary<string, string>();
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT Index, Model FROM Win32_DiskDrive"))
                    foreach (ManagementObject o in s.Get()) models[o["Index"].ToString()] = (o["Model"] ?? "").ToString().Trim();
            }
            catch { }

            // 153 : Windows a dû recommencer une lecture, ça a fini par marcher. Les autres : vraies erreurs.
            // 129 : le disque n'a pas répondu et Windows a dû le relancer (image figée pendant ce temps)
            var hung = Events("EventID=129").Where(e => Freeze.Kind(new Ev(e.TimeCreated ?? DateTime.MinValue, e.ProviderName, e.Id)) == "disk").ToList();
            if (hung.Count > 0)
            {
                quiet = false;
                res.Add(new Item(Sections.Health, "Disque qui ne répond plus par moments", St.Tune,
                    "Un disque a cessé de répondre et Windows a dû le relancer " + When(hung) + ". Pendant ce temps le PC se fige. Sauvegarde ce qui compte, mets à jour le firmware du SSD, et sur un disque SATA change le câble.")
                    .Link("Observateur", "eventvwr.msc").WithHelp(Freeze.Help));
            }

            var disk = Events("(Provider[@Name='disk'] and (EventID=7 or EventID=11 or EventID=51 or EventID=153)) or (Provider[@Name='Ntfs'] and EventID=55) or (Provider[@Name='stornvme'] and EventID=11)");
            foreach (var g in disk.GroupBy(e => DiskNumber(e)))
            {
                quiet = false;
                string name;
                if (g.Key == null || !models.TryGetValue(g.Key, out name)) name = g.Key == null ? "un disque" : "le disque " + g.Key;
                var serious = g.Where(e => e.Id != 153).ToList();
                if (serious.Count > 0)
                    res.Add(new Item(Sections.Health, "Erreurs sur " + name, St.Tune,
                        "Erreurs de lecture ou d'écriture " + When(serious) + ". Sauvegarde dès maintenant ce qu'il contient d'important, puis vérifie son câble ou remplace-le."));
                else
                    res.Add(new Item(Sections.Health, "Lectures difficiles sur " + name, St.Check,
                        "Windows a dû recommencer une lecture " + When(g.ToList()) + ". Ça a fini par marcher, mais c'est souvent le signe d'un disque qui vieillit ou d'un câble fatigué. Garde une copie de ce qui compte et évite d'y installer tes jeux."));
            }

            if (quiet)
                res.Add(new Item(Sections.Health, "Matériel, réseau et disques", St.Ok, "Aucune erreur dans les journaux de Windows depuis " + Days + " jours."));
            return res;
        }

        static string AdapterName(EventRecord e)
        {
            // Les champs contiennent un GUID, des nombres et le nom lisible de la carte
            try
            {
                foreach (var p in e.Properties)
                {
                    var s = p.Value as string;
                    if (s != null && Regex.IsMatch(s, "[A-Za-z]{3}") && !Regex.IsMatch(s, @"^\{?[0-9a-fA-F]{8}-")) return s.Trim();
                }
            }
            catch { }
            return "carte inconnue";
        }

        static string DiskNumber(EventRecord e)
        {
            try
            {
                var m = Regex.Match(e.FormatDescription() ?? "", @"\b(?:disque|disk|Harddisk)\s*(\d+)", RegexOptions.IgnoreCase);
                if (m.Success) return m.Groups[1].Value;
            }
            catch { }
            return null;
        }

        public static List<Item> Antivirus()
        {
            var res = new List<Item>();
            var found = new List<KeyValuePair<string, int>>();
            using (var s = new ManagementObjectSearcher(@"root\SecurityCenter2", "SELECT displayName, productState FROM AntiVirusProduct"))
                foreach (ManagementObject o in s.Get())
                    found.Add(new KeyValuePair<string, int>((o["displayName"] ?? "").ToString(), Convert.ToInt32(o["productState"])));

            // productState : octet du milieu 0x10 = protection active, octet du bas 0x10 = définitions périmées
            var active = found.Where(a => ((a.Value >> 8) & 0x10) != 0).ToList();
            if (active.Count == 0)
            {
                res.Add(new Item(Sections.Health, "Antivirus", St.Tune, "Aucune protection en temps réel n'est active.").Link("Sécurité Windows", "windowsdefender:"));
                return res;
            }
            foreach (var a in active)
            {
                bool old = (a.Value & 0x10) != 0;
                res.Add(old
                    ? new Item(Sections.Health, "Antivirus " + a.Key, St.Tune, "Actif, mais ses définitions ne sont pas à jour.").Link("Sécurité Windows", "windowsdefender:")
                    : new Item(Sections.Health, "Antivirus " + a.Key, St.Ok, "Actif et à jour."));
            }
            return res;
        }

        // ---------- Démarrage et arrière-plan ----------
        static bool Approved(RegistryKey hive, string list, string name)
        {
            using (var k = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\" + list))
            {
                var v = k == null ? null : k.GetValue(name) as byte[];
                return v == null || v.Length == 0 || (v[0] & 1) == 0;   // 03 = désactivé dans le Gestionnaire des tâches
            }
        }

        public static List<Item> Startup()
        {
            var names = new List<string>();
            var keys = new[]
            {
                Tuple.Create(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", "Run"),
                Tuple.Create(Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Run", "Run"),
                Tuple.Create(Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", "Run32"),
            };
            foreach (var k in keys)
                using (var run = k.Item1.OpenSubKey(k.Item2))
                {
                    if (run == null) continue;
                    foreach (var n in run.GetValueNames())
                        if (n != "" && Approved(k.Item1, k.Item3, n)) names.Add(n);
                }
            foreach (var pair in new[] { Tuple.Create(Environment.SpecialFolder.Startup, Registry.CurrentUser), Tuple.Create(Environment.SpecialFolder.CommonStartup, Registry.LocalMachine) })
            {
                string dir = Environment.GetFolderPath(pair.Item1);
                if (!Directory.Exists(dir)) continue;
                foreach (var f in Directory.GetFiles(dir).Where(f => !f.EndsWith("desktop.ini", StringComparison.OrdinalIgnoreCase)))
                    if (Approved(pair.Item2, "StartupFolder", Path.GetFileName(f))) names.Add(Path.GetFileNameWithoutExtension(f));
            }
            names = names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();
            string list = string.Join(", ", names.Take(8)) + (names.Count > 8 ? "…" : "");
            var res = new List<Item>();
            if (names.Count > 10)
                res.Add(new Item(Sections.Perf, "Programmes au démarrage", St.Tune,
                    names.Count + " programmes se lancent avec Windows et tournent pendant tes parties : " + list + ". Désactive ceux dont tu n'as pas besoin tout le temps.")
                    .Versions(names.Count + " actifs", null).Link("Réglage", "ms-settings:startupapps"));
            else
                res.Add(new Item(Sections.Perf, "Programmes au démarrage", St.Ok, names.Count == 0 ? "Aucun." : list).Versions(names.Count + " actifs", null).Link("Réglage", "ms-settings:startupapps"));
            return res;
        }

        static bool Running(params string[] names)
        {
            foreach (var n in names)
            {
                var p = Process.GetProcessesByName(n);
                foreach (var x in p) x.Dispose();
                if (p.Length > 0) return true;
            }
            return false;
        }

        public static List<Item> Background()
        {
            var res = new List<Item>();
            if (Running("wallpaper64", "wallpaper32"))
                res.Add(new Item(Sections.Perf, "Wallpaper Engine", St.Check,
                    "Il tourne en ce moment et prend de la mémoire vidéo. Dans ses paramètres, onglet Performances, règle « Autre application en plein écran » sur « Pause » ou « Stop »."));
            if (Running("AUEPMaster", "AUEPDU"))
                res.Add(new Item(Sections.Perf, "Programme d'expérience utilisateur AMD", St.Check,
                    "Il envoie des statistiques à AMD et peut prendre un cœur du processeur par moments. Tu peux le désactiver dans AMD Software, ou désinstaller « AMD User Experience Program » depuis les applications installées.")
                    .Link("Applications", "ms-settings:appsfeatures"));
            return res;
        }
    }
}
