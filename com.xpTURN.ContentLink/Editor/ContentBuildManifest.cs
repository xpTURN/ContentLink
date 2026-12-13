using System;
using System.IO;
using UnityEditor.Build;
using UnityEngine;

namespace xpTURN.ContentLink.Editor
{
    /// <summary>
    /// The manifest BuildContentDirectory writes next to its files: BuildManifestHash.txt names it, and it lists the
    /// serialized files (with their dependencies) and which one holds each loadable. The format is undocumented, so
    /// reading is defensive: a shape we do not recognise leaves the result without a mapping and never fails the build.
    /// The members here are version 1, what 6000.6 writes. 6000.7 writes version 2, which is read into the same members:
    /// it lists no loadables, so <see cref="Loadables"/> and <see cref="RootAssets"/> come from the ContentLayout.json the
    /// editor keeps in its build history, and are null when that has none of this manifest.
    /// </summary>
    [Serializable]
    public sealed class ContentBuildManifest
    {
        /// <summary>The newest manifest version this package reads; every version from 1 on is read.</summary>
        public const int KnownVersion = 2;
        public const string HashFile = "BuildManifestHash.txt";

        [Serializable] public sealed class BuildInfoData { public string BuildName; public bool BuiltWithTypeTrees; }
        /// <summary>ObjectIdHash is what <see cref="ContentBuildRunner.ObjectIdHash"/> gives for the loadable's id: the engine's object-id hash on 6000.6, "&lt;asset GUID&gt;:&lt;local id&gt;" on 6000.7.</summary>
        [Serializable] public sealed class LoadableData { public string ObjectIdHash; public int SerializedFile; public long Identifier; }
        [Serializable] public sealed class LoadableSceneData { public string GUID; public string Path; public int SerializedFile; }
        [Serializable] public sealed class SerializedFileData { public int Index; public string ID; public bool IsBuiltIn; public int[] SerializedFileDependencies; public string ContentHash; }

        public int Version;
        public BuildInfoData BuildInfo;
        public string[] RootAssets;
        public LoadableData[] Loadables;
        public LoadableSceneData[] LoadableScenes;
        public SerializedFileData[] SerializedFiles;

        /// <summary>Reads the manifest of a build output. Null (with the reason logged) when it is not there or not a shape we know.</summary>
        public static ContentBuildManifest Read(string outputPath, out string manifestPath)
        {
            manifestPath = "";
            var hashFile = Path.Combine(outputPath, HashFile);
            if (!File.Exists(hashFile)) return null;

            var hash = File.ReadAllText(hashFile).Trim();
            var path = Path.Combine(outputPath, hash + ".json");
            if (!File.Exists(path)) return null;   // archive builds keep the manifest inside the archive

            ContentBuildManifest manifest;
            int version;
            try
            {
                var json = File.ReadAllText(path);
                version = JsonUtility.FromJson<VersionOnly>(json)?.Version ?? 0;
                manifest = version == 1 ? JsonUtility.FromJson<ContentBuildManifest>(json) : version == 2 ? FromVersion2(JsonUtility.FromJson<Version2>(json)) : null;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ContentLink] could not parse the build manifest '{path}': {e.Message}. The result has no loadable → file mapping.");
                return null;
            }
            if (manifest == null || manifest.SerializedFiles == null)
            {
                Debug.LogWarning($"[ContentLink] build manifest '{path}' is version {version} — this package knows versions 1 to {KnownVersion}. The result has no loadable → file mapping.");
                return null;
            }
            manifestPath = path.Replace('\\', '/');
            if (version == 2 && !ReadLayout(manifest, hash, out var why))
                Debug.LogWarning($"[ContentLink] build manifest '{path}' lists no loadables and {why}: whether another catalog names an asset this build carries is not checked (its scenes are), post-processors and partitioners get no Loadables, and the duplicate report counts the catalogs' own files.");
            return manifest;
        }

        // ───────────── version 2 (6000.7) ─────────────

        const string k_LayoutFile = "ContentLayout.json";
        const int k_LayoutVersion = 3;

        [Serializable] sealed class VersionOnly { public int Version; }
        [Serializable] sealed class Version2 { public int Version; public BuildInfoData BuildInfo; public LoadableSceneData[] LoadableScenes; public Version2File[] SerializedFiles; }
        [Serializable] sealed class Version2File { public int Index; public string StableId; public bool IsBuiltIn; public int[] SerializedFileDependencies; public string ContentHash; }
        [Serializable] sealed class LayoutData { public string BuildManifestHash; public int[] RootAssets; public LayoutLoadable[] LoadableObjectIds; }
        [Serializable] sealed class LayoutLoadable { public string GUID; public long LFID; public int SerializedFile; }

        /// <summary>The key of a loadable whose id has no object-id hash: the asset's GUID and the object's local id in it.</summary>
        internal static string KeyOf(string guid, long localId) => guid + ":" + localId;

        /// <summary>The asset GUID of a <see cref="KeyOf"/> key; null for an object-id hash.</summary>
        internal static string GuidOfKey(string key)
        {
            int colon = key.IndexOf(':');
            return colon < 0 ? null : key.Substring(0, colon);
        }

        static ContentBuildManifest FromVersion2(Version2 from)
        {
            if (from?.SerializedFiles == null) return null;
            return new ContentBuildManifest
            {
                Version = from.Version, BuildInfo = from.BuildInfo, LoadableScenes = from.LoadableScenes,
                // StableId is version 1's ID without its extension; a built-in file's has none in either
                SerializedFiles = Array.ConvertAll(from.SerializedFiles, f => new SerializedFileData
                {
                    Index = f.Index, ID = f.IsBuiltIn ? f.StableId : f.StableId + ".cfid", IsBuiltIn = f.IsBuiltIn,
                    SerializedFileDependencies = f.SerializedFileDependencies, ContentHash = f.ContentHash,
                }),
            };
        }

        /// <summary>Fills Loadables and RootAssets from the build history's layout of the manifest with this hash. False, with neither filled, when there is none this package can read.</summary>
        static bool ReadLayout(ContentBuildManifest manifest, string hash, out string why)
        {
            why = null;
            try
            {
                if (!BuildHistory.TryGetBuildSummaryForManifestHash(Hash128.Parse(hash), out var summary) || !BuildHistory.TryGetFilePath(summary.BuildSessionGUID, k_LayoutFile, out var path))
                {
                    why = $"the editor's build history has no {k_LayoutFile} of it";
                    return false;
                }
                var json = File.ReadAllText(path);
                int version = JsonUtility.FromJson<VersionOnly>(json)?.Version ?? 0;
                if (version != k_LayoutVersion)
                {
                    why = $"'{path}' is version {version} — this package knows version {k_LayoutVersion}";
                    return false;
                }
                var layout = JsonUtility.FromJson<LayoutData>(json);
                if (layout.BuildManifestHash != hash)
                {
                    why = $"'{path}' is of another manifest ({layout.BuildManifestHash})";
                    return false;
                }
                var loadables = Array.ConvertAll(layout.LoadableObjectIds, l => new LoadableData { ObjectIdHash = KeyOf(l.GUID, l.LFID), SerializedFile = l.SerializedFile, Identifier = l.LFID });   // SerializedFile: the layout lists the files in the manifest's order
                manifest.RootAssets = Array.ConvertAll(layout.RootAssets, i => loadables[i].ObjectIdHash);
                manifest.Loadables = loadables;
                return true;
            }
            catch (Exception e)
            {
                why = $"its {k_LayoutFile} could not be read ({e.Message})";
                return false;
            }
        }

        /// <summary>Serialized files that are not engine built-ins — the ones this build wrote, root catalogs included.</summary>
        public int ContentFileCount()
        {
            int n = 0;
            if (SerializedFiles != null) foreach (var f in SerializedFiles) if (!f.IsBuiltIn) ++n;
            return n;
        }

        // Note: SerializedFiles[i].ID ("<hash>.cfid"; version 2 calls it StableId and leaves the extension out) is the name other serialized files reference this one by, not
        // its name on disk — none of them matches a "<hash>.cf" in the output folder (measured on 6000.6).
        // SerializedFiles[i].ContentHash is the name on disk: "<ContentHash>.cf" (measured on 6000.6; built-in
        // entries have none). .resS and .resource files are not listed at all.

        /// <summary>The serialized file's name on disk ("&lt;ContentHash&gt;.cf"), or null when the manifest did not say (built-ins, older manifests).</summary>
        public static string FileOf(SerializedFileData file)
            => file == null || string.IsNullOrEmpty(file.ContentHash) ? null : file.ContentHash + ".cf";
    }
}
