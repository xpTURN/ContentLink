using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using Profile = xpTURN.ContentLink.Editor.ContentBuildSettings.Profile;

namespace xpTURN.ContentLink.Editor
{
    /// <summary>Files a build carries that another profile's last build carries too: each directory holds its own copy, on disk and in memory.</summary>
    public sealed class ContentDuplicate
    {
        public string Profile = "";                         // the other profile
        public int Files;
        public long Bytes;                                  // this build's bytes of those files
        public string[] Likely = Array.Empty<string>();     // assets both profiles depend on — where the files probably come from
    }

    /// <summary>
    /// Compares a build's content files with the other profiles' last outputs. The engine names a content file after its content,
    /// so one name in two outputs is one set of bytes in both. A packed output is read through its index (the files of each archive);
    /// an engine archive cannot be read and is not compared. The catalog's own files are in every directory and are left out.
    /// </summary>
    public static class ContentDependencyReport
    {
        public static bool IsContentFile(string name) =>
            name.EndsWith(".cf", StringComparison.Ordinal) || name.EndsWith(".resS", StringComparison.Ordinal) || name.EndsWith(".resource", StringComparison.Ordinal);

        /// <summary>Called after the engine built <paramref name="profile"/> and before its files are packed. Fills Duplicates and NotCompared — information, not a warning: the build's summary line says it.</summary>
        public static void Compare(Profile profile, ContentBuildResult result, IReadOnlyList<Profile> profiles)
        {
            var mine = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var f in result.Files)
                if (f.IndexOf('/') < 0 && IsContentFile(f)) mine[f] = new FileInfo(Path.Combine(profile.OutputPath, f)).Length;
            if (mine.Count == 0) return;   // an engine archive: its files are inside
            foreach (var f in CatalogFiles(result.Manifest)) mine.Remove(f);

            HashSet<string> dependencies = null;   // this profile's: gathered once, and only when another output shares files
            foreach (var other in profiles)
            {
                if (other == null || ReferenceEquals(other, profile) || other.Name == profile.Name || string.IsNullOrEmpty(other.OutputPath)) continue;
                if (ContentBuildSettings.SameFolder(other.OutputPath, profile.OutputPath)) continue;
                var theirs = FilesOf(other.OutputPath, out bool opaque);
                if (opaque) { result.NotCompared.Add(other.Name); continue; }
                if (theirs == null) continue;   // not built
                int n = 0;
                long bytes = 0;
                foreach (var kv in mine)
                    if (theirs.Contains(kv.Key)) { ++n; bytes += kv.Value; }
                if (n == 0) continue;
                var dup = new ContentDuplicate { Profile = other.Name, Files = n, Bytes = bytes, Likely = Likely(dependencies ??= Dependencies(profile), other) };
                result.Duplicates.Add(dup);
            }
        }

        /// <summary>The root catalogs' files and the files they depend on, as the manifest names them.</summary>
        static IEnumerable<string> CatalogFiles(ContentBuildManifest manifest)
        {
            if (manifest?.RootAssets == null || manifest.Loadables == null || manifest.SerializedFiles == null) yield break;
            var roots = new HashSet<string>(manifest.RootAssets, StringComparer.Ordinal);
            foreach (var l in manifest.Loadables)
            {
                if (!roots.Contains(l.ObjectIdHash) || (uint)l.SerializedFile >= (uint)manifest.SerializedFiles.Length) continue;
                var sf = manifest.SerializedFiles[l.SerializedFile];
                var own = ContentBuildManifest.FileOf(sf);
                if (own != null) yield return own;
                foreach (int i in sf.SerializedFileDependencies ?? Array.Empty<int>())
                    if ((uint)i < (uint)manifest.SerializedFiles.Length && ContentBuildManifest.FileOf(manifest.SerializedFiles[i]) is string dep) yield return dep;
            }
        }

        /// <summary>The content file names of a previous build in <paramref name="folder"/>, or null when there is none; opaque for an engine archive.</summary>
        static HashSet<string> FilesOf(string folder, out bool opaque)
        {
            opaque = false;
            if (!File.Exists(Path.Combine(folder, ContentBuildManifest.HashFile))) return null;
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (File.Exists(Path.Combine(folder, ContentArchives.IndexFile)))
            {
                var index = ContentArchives.ReadIndex(folder);
                if (index == null) return null;
                foreach (var a in index.Archives)
                    foreach (var f in a.Files ?? Array.Empty<string>())
                        if (IsContentFile(f)) set.Add(f);
                return set;
            }
            foreach (var path in Directory.GetFiles(folder))
            {
                var name = Path.GetFileName(path);
                if (name.EndsWith(ContentArchives.ArchiveExtension, StringComparison.Ordinal)) { opaque = true; return null; }
                if (IsContentFile(name)) set.Add(name);
            }
            return set;
        }

        /// <summary>The assets both roots depend on, scripts left out — a prediction: what the files are made of, by name.</summary>
        static string[] Likely(HashSet<string> mine, Profile b)
        {
            var theirs = Dependencies(b);
            var both = new List<string>();
            foreach (var d in mine) if (theirs.Contains(d)) both.Add(d);
            both.Sort(StringComparer.Ordinal);
            return both.ToArray();
        }

        /// <summary>What the assets under the folders the profile's categories cover depend on. Found without a scan: a scan reports the root's own problems, which belong to that profile's build, not this one.</summary>
        static HashSet<string> Dependencies(Profile p)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(p.SourceRoot) || !AssetDatabase.IsValidFolder(p.SourceRoot)) return set;
            var folders = new List<string>();
            foreach (var entry in p.Catalogs ?? Array.Empty<ContentBuildSettings.CatalogEntry>())
            {
                var sub = ContentBuildSettings.NormalizeSubFolder(entry?.SubFolder);
                var folder = sub.Length == 0 ? p.SourceRoot : p.SourceRoot + "/" + sub;
                if (AssetDatabase.IsValidFolder(folder) && !folders.Contains(folder)) folders.Add(folder);
            }
            if (folders.Count == 0) return set;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var guid in AssetDatabase.FindAssets("", folders.ToArray()))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path) || AssetDatabase.IsValidFolder(path) || !seen.Add(path)) continue;
                foreach (var d in AssetDatabase.GetDependencies(path, true))
                    if (!d.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !d.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && d != path) set.Add(d);
            }
            return set;
        }

        /// <summary>What a build shares with other profiles' builds, in one sentence — "" when nothing (the window's last build shows it too).</summary>
        public static string Shares(ContentBuildResult r)
        {
            if (r.Duplicates.Count == 0 && r.NotCompared.Count == 0) return "";
            var parts = new List<string>();
            foreach (var d in r.Duplicates)
                parts.Add($"{d.Files} files ({d.Bytes / 1024.0:F1} KB) also in '{d.Profile}'{(d.Likely.Length > 0 ? $", likely from {Few(d.Likely)}" : "")}");
            if (r.NotCompared.Count > 0) parts.Add($"not compared with {string.Join(", ", r.NotCompared)} (engine archive)");
            return "each directory holds its own copy of what it shares: " + string.Join("; ", parts);
        }

        /// <summary>The part of a build's summary line that says what it shares with other profiles' builds — "" when nothing.</summary>
        public static string Line(ContentBuildResult r) => Shares(r) is var shares && shares.Length > 0 ? " · " + shares : "";

        static string Few(string[] list) => list.Length <= 5 ? string.Join(", ", list) : string.Join(", ", list, 0, 5) + $" and {list.Length - 5} more";

        /// <summary>One line for the end of Build all: every pair found, and the profiles that could not be compared.</summary>
        public static string Summary(IEnumerable<ContentBuildResult> results)
        {
            var lines = new List<string>();
            var notCompared = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var r in results)
            {
                foreach (var d in r.Duplicates) lines.Add($"{r.ProfileName} ↔ {d.Profile}: {d.Files} files, {d.Bytes / 1024.0:F1} KB");
                foreach (var n in r.NotCompared) notCompared.Add(n);
            }
            if (lines.Count == 0 && notCompared.Count == 0) return null;
            return "[ContentLink] duplicated content between profiles — " + (lines.Count == 0 ? "none" : string.Join(" · ", lines))
                   + (notCompared.Count == 0 ? "" : $" · not compared (engine archive): {string.Join(", ", notCompared)}");
        }
    }
}
