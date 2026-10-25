using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using DeliveryMode = xpTURN.ContentLink.Editor.ContentBuildSettings.DeliveryMode;
using Profile = xpTURN.ContentLink.Editor.ContentBuildSettings.Profile;

namespace xpTURN.ContentLink.Editor
{
    /// <summary>
    /// What a build of a profile whose delivery is not Manual was made for — the compatibility fields of a packed index, for every
    /// archive mode — written into the output folder as ContentLinkBuild.json. The player build reads it before it ships the folder.
    /// </summary>
    [Serializable]
    public sealed class ContentBuildStamp
    {
        public const string FileName = "ContentLinkBuild.json";

        public string Profile = "";
        public string Target = "";
        public string UnityVersion = "";
        public bool TypeTrees = true;
        public int CatalogLayout;
        public string ContentVersion = "";
        public string Archive = "";   // the profile's archive mode the build was made with — "" in a stamp written before it was recorded
        public string BuiltAt = "";   // UTC, round-trip format

        public static ContentBuildStamp Read(string outputPath)
        {
            var path = Path.Combine(outputPath, FileName);
            if (!File.Exists(path)) return null;
            try { return JsonUtility.FromJson<ContentBuildStamp>(File.ReadAllText(path)); }
            catch (Exception) { return null; }
        }

        public void Write(string outputPath) => File.WriteAllText(Path.Combine(outputPath, FileName), JsonUtility.ToJson(this, true));

        public ContentArchives.Index ToIndex() => new ContentArchives.Index { Profile = Profile, Target = Target, UnityVersion = UnityVersion, TypeTrees = TypeTrees, CatalogLayout = CatalogLayout, ContentVersion = ContentVersion };
    }

    /// <summary>
    /// Ships the builds of the profiles whose delivery is BuiltIn or BuiltInAndRemote in every player build, at
    /// StreamingAssets/ContentLink/&lt;profile&gt;, without copying them into the project. What it ships is decided before the build
    /// (PrepareForBuild); a profile that cannot be shipped fails the build where the report counts it (OnPreprocessBuild).
    /// </summary>
    public sealed class ContentPlayerBuild : BuildPlayerProcessor, IPreprocessBuildWithReport
    {
        public sealed class Entry { public Profile Profile; public string Source = ""; public string InStreamingAssets = ""; public long Bytes; }

        public sealed class PlanResult
        {
            public readonly List<Entry> Entries = new();
            public readonly List<string> Errors = new();
            public string Summary;   // null when every profile is Manual: nothing to say
        }

        static PlanResult s_Plan;
        static string s_PreparedFor;
        static string s_PrepareError;   // the planning threw: the build fails with it

        public override int callbackOrder => 0;

        /// <summary>The build targets a player of <paramref name="target"/> loads — the runtime's table, by build target; null = not in the table.</summary>
        public static string[] TargetsLoadedBy(BuildTarget target)
        {
            switch (target)
            {
                case BuildTarget.StandaloneOSX: return ContentArchives.TargetsOf(RuntimePlatform.OSXPlayer);
                case BuildTarget.StandaloneWindows:
                case BuildTarget.StandaloneWindows64: return ContentArchives.TargetsOf(RuntimePlatform.WindowsPlayer);
                case BuildTarget.StandaloneLinux64: return ContentArchives.TargetsOf(RuntimePlatform.LinuxPlayer);
                case BuildTarget.iOS: return ContentArchives.TargetsOf(RuntimePlatform.IPhonePlayer);
                case BuildTarget.Android: return ContentArchives.TargetsOf(RuntimePlatform.Android);
                default: return null;
            }
        }

        /// <summary>What a player build for <paramref name="target"/> ships, and why a profile cannot be shipped. Reads the outputs; writes nothing.</summary>
        public static PlanResult Plan(IReadOnlyList<Profile> profiles, BuildTarget target)
        {
            var plan = new PlanResult();
            var builtIn = new List<string>();
            var remote = new List<string>();
            var manual = new List<string>();
            bool any = false;
            foreach (var p in profiles)
            {
                if (p == null) continue;
                if (!Enum.IsDefined(typeof(DeliveryMode), p.Delivery)) { any = true; plan.Errors.Add($"'{p.Name}': delivery {(int)p.Delivery} is not a DeliveryMode — fix ProjectSettings/ContentLinkBuild.asset"); continue; }
                if (p.Delivery == DeliveryMode.Manual) { manual.Add(p.Name); continue; }
                any = true;
                long bytes = Bytes(p.OutputPath);
                if (!ContentBuildSettings.ShipsInPlayer(p.Delivery)) { remote.Add($"{p.Name} {Size(bytes)}"); continue; }
                int before = plan.Errors.Count;
                var rules = new List<string>();
                ContentBuildSettings.instance.ValidateDelivery(p, rules);
                foreach (var e in rules) plan.Errors.Add($"'{p.Name}' ({p.Delivery}): {e}");
                if (plan.Errors.Count == before) Check(p, target, plan.Errors);
                if (plan.Errors.Count > before) continue;
                plan.Entries.Add(new Entry { Profile = p, Source = Path.GetFullPath(p.OutputPath), InStreamingAssets = $"{ContentBuildSettings.PlayerFolder}/{p.Name}", Bytes = bytes });
                builtIn.Add($"{p.Name} {Size(bytes)}");
            }
            if (any)
                plan.Summary = $"[ContentLink] player build ({target}): built in — {List(builtIn)} · remote — {List(remote)} · manual — {List(manual)}";
            return plan;

            static string List(List<string> l) => l.Count == 0 ? "none" : string.Join(", ", l);
        }

        static void Check(Profile p, BuildTarget target, List<string> errors)
        {
            string who = $"'{p.Name}' ({p.Delivery})";
            if (string.IsNullOrEmpty(p.OutputPath) || !File.Exists(Path.Combine(p.OutputPath, ContentBuildManifest.HashFile)))
            {
                errors.Add($"{who} has no build at '{p.OutputPath}' — build it first (Window > ContentLink > Build Window, or ContentBuildCLI.Build)");
                return;
            }
            var stamp = ContentBuildStamp.Read(p.OutputPath);
            if (stamp == null) { errors.Add($"{who}: '{p.OutputPath}' has no {ContentBuildStamp.FileName}: it was built before its delivery was set, not by ContentLink, or its last build failed — rebuild it"); return; }
            if (stamp.Profile != p.Name) { errors.Add($"{who}: '{p.OutputPath}' holds a build of profile '{stamp.Profile}' — rebuild it"); return; }
            if (stamp.Archive != p.Archive.ToString()) { errors.Add($"{who}: '{p.OutputPath}' was built {(stamp.Archive.Length == 0 ? "before its archive mode was recorded" : "as " + stamp.Archive)}, the profile is {p.Archive} — rebuild it"); return; }
            var loads = TargetsLoadedBy(target) ?? new[] { target.ToString() };   // a target outside the table loads what was built for it
            if (!ContentArchives.CheckCompatible(stamp.ToIndex(), target.ToString(), loads, out var why))
            {
                errors.Add($"{who} cannot ship in this player: {why} — rebuild it for {target}");
                return;
            }
            if (File.Exists(Path.Combine(p.OutputPath, ContentArchives.IndexFile)))
            {
                var index = ContentArchives.ReadIndex(p.OutputPath);
                if (index == null) errors.Add($"{who}: '{p.OutputPath}' has an {ContentArchives.IndexFile} that cannot be read — rebuild it");
                else if (index.Profile != p.Name) errors.Add($"{who}: '{p.OutputPath}' holds a packed build of profile '{index.Profile}' — rebuild it");
                else if (!ContentArchives.CheckCompatible(index, target.ToString(), loads, out why)) errors.Add($"{who} cannot ship in this player: {why} — rebuild it for {target}");
            }
        }

        /// <summary>The bytes of the build in <paramref name="folder"/>, or -1 when it holds none (no hash file) — the build window counts with this too.</summary>
        internal static long Bytes(string folder)
        {
            if (string.IsNullOrEmpty(folder) || !File.Exists(Path.Combine(folder, ContentBuildManifest.HashFile))) return -1;
            long n = 0;
            foreach (var f in Directory.GetFiles(folder, "*", SearchOption.AllDirectories)) n += new FileInfo(f).Length;
            return n;
        }

        static string Size(long bytes) => bytes < 0 ? "(no build)" : $"{bytes / (1024.0 * 1024.0):F1} MB";

        public override void PrepareForBuild(BuildPlayerContext context)
        {
            s_Plan = null;
            s_PreparedFor = null;
            s_PrepareError = null;
            var profiles = ContentBuildSettings.instance.Profiles;
            bool any = false;
            foreach (var p in profiles) if (p != null && p.Delivery != DeliveryMode.Manual) { any = true; break; }
            if (!any) return;   // every profile Manual: nothing to plan or ship
            try
            {
                s_PreparedFor = Path.GetFullPath(context.BuildPlayerOptions.locationPathName);
                s_Plan = Plan(profiles, context.BuildPlayerOptions.target);
                foreach (var e in s_Plan.Entries) context.AddAdditionalPathToStreamingAssets(e.Source, e.InStreamingAssets);
                if (s_Plan.Summary != null) Debug.Log(s_Plan.Summary);
            }
            catch (Exception e) { s_PrepareError = $"[ContentLink] the player build could not be planned: {e.GetType().Name}: {e.Message}"; }   // thrown here, the build would end Unknown with no error
        }

        public void OnPreprocessBuild(BuildReport report)
        {
            var failed = s_PrepareError;
            s_PrepareError = null;
            if (failed != null) { s_Plan = null; s_PreparedFor = null; throw new BuildFailedException(failed); }
            var plan = s_Plan;
            bool prepared = plan != null && s_PreparedFor != null && string.Equals(s_PreparedFor, Path.GetFullPath(report.summary.outputPath), StringComparison.Ordinal);
            s_Plan = null;
            s_PreparedFor = null;
            if (!prepared)
            {
                foreach (var p in ContentBuildSettings.instance.Profiles)
                    if (p != null && ContentBuildSettings.ShipsInPlayer(p.Delivery))
                        throw new BuildFailedException($"[ContentLink] this player build did not run ContentPlayerBuild.PrepareForBuild, so the built-in profiles ('{p.Name}' …) were not added to StreamingAssets/{ContentBuildSettings.PlayerFolder} — build the player with BuildPipeline.BuildPlayer or the Build Profiles window");
                return;
            }
            if (plan.Errors.Count > 0)
                throw new BuildFailedException("[ContentLink] the player cannot ship its built-in content:\n  " + string.Join("\n  ", plan.Errors));
        }
    }
}
