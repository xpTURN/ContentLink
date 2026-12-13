using System;
using System.IO;
using UnityEditor;
using UnityEngine.TestTools;
using xpTURN.ContentLink.Editor;
using Archive = xpTURN.ContentLink.Editor.ContentBuildSettings.ArchiveMode;
using Delivery = xpTURN.ContentLink.Editor.ContentBuildSettings.DeliveryMode;

namespace xpTURN.ContentLink.Tests.Editor
{
    /// <summary>
    /// The delivery profiles of the tests: built outside Assets/ by the EditMode suite
    /// (<see cref="Build"/>), added to the build settings for a PlayMode or player run by the prebuild hook — the player build
    /// ships the built-in ones from there — and taken out again by the cleanup. The settings file is never written.
    /// </summary>
    public sealed class DeliveryTestContent : IPrebuildSetup, IPostBuildCleanup
    {
        // the names DeliveryContent gives the runtime test assemblies (this assembly does not reference them)
        public const string Packed = "DlvPb", Flat = "DlvNb", Both = "DlvBr", Remote = "DlvRr", Engine = "DlvEg";
        public const string OutputBase = "Build/DeliveryTests";
        public const string BuildMenu = "Window/ContentLink/Tests/Build Delivery Content";

        public static readonly (string Name, Delivery Delivery, Archive Archive, string Root)[] Profiles =
        {
            (Packed, Delivery.BuiltIn, Archive.Packed, "Assets/TestContent/A"),
            (Flat, Delivery.BuiltIn, Archive.None, "Assets/TestContent/B"),
            (Both, Delivery.BuiltInAndRemote, Archive.Packed, "Assets/TestContent/D"),
            (Remote, Delivery.Remote, Archive.Packed, "Assets/TestDelivery/Y"),
            (Engine, Delivery.Manual, Archive.Engine, "Assets/TestContent/C"),
        };

        public static string OutputOf(string name) => $"{OutputBase}/{name}";
        public static bool IsBuilt(string name) => File.Exists(Path.Combine(OutputOf(name), ContentBuildManifest.HashFile));

        static string s_Snapshot;

        /// <summary>Adds the profiles to the settings in memory (an existing one of the name is replaced). Returns the settings as they were, to put back.</summary>
        public static string Add()
        {
            var s = ContentBuildSettings.instance;
            var before = EditorJsonUtility.ToJson(s);
            foreach (var (name, delivery, archive, root) in Profiles)
            {
                var p = s.Find(name) ?? s.Add(name);
                p.SourceRoot = root;
                p.OutputPath = OutputOf(name);
                p.Archive = archive;
                p.Delivery = delivery;
                p.Compression = archive == Archive.None ? ContentBuildSettings.CompressionKind.Uncompressed : ContentBuildSettings.CompressionKind.LZ4;
                p.Catalogs = new[] { new ContentBuildSettings.CatalogEntry { CreateAt = $"{TestContentBuild.GeneratedFolder}/Delivery_{name}.asset" } };
            }
            s.MarkDirty();
            ContentLinkEditorUtility.Invalidate();
            return before;
        }

        public static void Restore(string snapshot)
        {
            if (snapshot == null) return;
            EditorJsonUtility.FromJsonOverwrite(snapshot, ContentBuildSettings.instance);
            ContentBuildSettings.instance.MarkDirty();
            ContentLinkEditorUtility.Invalidate();
        }

        /// <summary>Builds every delivery profile into Build/DeliveryTests and leaves the settings as they were. Throws on a failed build.</summary>
        [MenuItem(BuildMenu)]
        public static void Build()
        {
            if (!AssetDatabase.IsValidFolder(TestContentBuild.GeneratedFolder)) AssetDatabase.CreateFolder("Assets/TestContent", "Generated");
            var snapshot = Add();
            try
            {
                foreach (var (name, _, _, _) in Profiles)
                {
                    var r = ContentBuildRunner.Build(ContentBuildSettings.instance.Find(name), showProgress: false);
                    if (!r.Succeeded) throw new InvalidOperationException($"[ContentLink.Tests] delivery content '{name}' did not build: {string.Join(" | ", r.Errors)}");
                }
            }
            finally { Restore(snapshot); }
        }

        public void Setup()
        {
            foreach (var (name, _, _, _) in Profiles)
                if (!IsBuilt(name))
                    throw new InvalidOperationException($"[ContentLink.Tests] delivery content '{name}' is not built. Run '{BuildMenu}' or the EditMode suite (DeliveryEditorTests) first.");
            if (s_Snapshot == null) s_Snapshot = Add();
        }

        public void Cleanup()
        {
            Restore(s_Snapshot);
            s_Snapshot = null;
        }
    }
}
