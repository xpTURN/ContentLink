using System;
using System.Collections;
using System.IO;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using xpTURN.ContentLink.Editor;

namespace xpTURN.ContentLink.Tests.Editor
{
    /// <summary>
    /// IMP023: the files under a content root are kept from one Play to the next and read again only after the project changed. What
    /// tells the simulation is the editor's own signal, so each way the set of files changes is checked against the real
    /// AssetDatabase: a list kept past one of them would answer for a file that is gone.
    /// </summary>
    [Category("Simulation")]
    public class SimulationPlayCycleTests
    {
        const string k_Generated = "Assets/TestContent/Generated";
        const string k_Root = "Assets/TestContent/Generated/PlayCycle";
        const string k_Output = "Build/Content/PlayCycle";   // never built: the project serves it

        string m_Snapshot, m_SourceRoot, m_CatalogPath, m_TempCatalog;
        bool m_Enabled;

        [SetUp]
        public void Prepare()
        {
            m_Snapshot = EditorJsonUtility.ToJson(ContentBuildSettings.instance);
            m_SourceRoot = ContentDirectoryBuilder.SourceRoot;
            m_CatalogPath = ContentDirectoryBuilder.CatalogPath;
            m_Enabled = ContentLinkSimulation.Enabled;
            m_TempCatalog = $"{k_Generated}/PlayCycle_{Guid.NewGuid():N}.asset";
            if (!AssetDatabase.IsValidFolder(k_Generated)) AssetDatabase.CreateFolder("Assets/TestContent", "Generated");
            AssetDatabase.DeleteAsset(k_Root);
            AssetDatabase.CreateFolder(k_Generated, "PlayCycle");
            AssetDatabase.CreateFolder(k_Root, "Sub");
            Write("a.txt"); Write("b.txt"); Write("Sub/c.txt");
            ContentLinkSimulation.Enabled = true;
            ContentLinkSimulation.Drop();
        }

        [TearDown]
        public void Restore()
        {
            ContentDirectoryBuilder.SourceRoot = m_SourceRoot;
            ContentDirectoryBuilder.CatalogPath = m_CatalogPath;
            AssetDatabase.DeleteAsset(m_TempCatalog);
            AssetDatabase.DeleteAsset(k_Root);
            EditorJsonUtility.FromJsonOverwrite(m_Snapshot, ContentBuildSettings.instance);
            ContentBuildSettings.instance.MarkDirty();
            ContentLinkSimulation.Drop();
            ContentLinkSimulation.Enabled = m_Enabled;
            ContentLinkEditorUtility.Invalidate();
        }

        static void Write(string file, string text = "text")
        {
            File.WriteAllText($"{k_Root}/{file}", text);
            AssetDatabase.ImportAsset($"{k_Root}/{file}");
        }

        /// <summary>A catalog that records the root, so the overlay holds it with no registration.</summary>
        void BuildCatalog()
        {
            ContentDirectoryBuilder.SourceRoot = k_Root;
            ContentDirectoryBuilder.CatalogPath = m_TempCatalog;
            Assert.That(ContentDirectoryBuilder.UpdateCatalog(), Is.True);
        }

        /// <summary>One Play's end and the next one's first lookup, as the editor's events drive them.</summary>
        static void NextPlay()
        {
            var changed = typeof(ContentLinkSimulation).GetMethod("OnPlayModeStateChanged", BindingFlags.NonPublic | BindingFlags.Static);
            changed.Invoke(null, new object[] { PlayModeStateChange.ExitingPlayMode });
            changed.Invoke(null, new object[] { PlayModeStateChange.ExitingEditMode });
            Assert.That(ContentLinkSimulation.TryGetPath("a", out _, out _), Is.False, "the overlay outlived the Play");
            ContentLinkSimulation.OverlayNameFor("0123456789abcdef0123456789abcdef", "", false);   // the first lookup makes the overlay
        }

        /// <summary>The list of files the simulation keeps for the root, null when it keeps none.</summary>
        static object KeptFiles()
        {
            var files = (IDictionary)typeof(ContentLinkSimulation).GetField("s_Files", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            return files[k_Root];
        }

        static string Answer(string name) => ContentLinkSimulation.TryGetPath(name, out var path, out _) ? path.Substring(k_Root.Length + 1) : null;

        /// <summary>T7 · T9: with nothing changed, or an asset's content only, the next Play is answered from the files kept.</summary>
        [Test]
        public void T9_NothingChangedOrOnlyContentSaved_TheFilesAreNotReadAgain()
        {
            BuildCatalog();
            var material = new Material(Shader.Find("Hidden/InternalErrorShader"));
            AssetDatabase.CreateAsset(material, $"{k_Root}/m.mat");
            NextPlay();
            var kept = KeptFiles();
            Assert.That(kept, Is.Not.Null, "the first Play keeps the files it read");
            Assert.That((Answer("a"), Answer("Sub/c"), Answer("m")), Is.EqualTo(("a.txt", "Sub/c.txt", "m.mat")));

            NextPlay();
            Assert.That(KeptFiles(), Is.SameAs(kept), "nothing changed");
            Assert.That((Answer("a"), Answer("Sub/c"), Answer("m")), Is.EqualTo(("a.txt", "Sub/c.txt", "m.mat")), "the same answers from the files kept");

            material.renderQueue = 2987;
            EditorUtility.SetDirty(material);
            AssetDatabase.SaveAssets();
            Write("a.txt", "other text");
            File.WriteAllText($"{k_Root}/b.txt", "other text, seen by a refresh");
            AssetDatabase.Refresh();
            NextPlay();
            Assert.That(KeptFiles(), Is.SameAs(kept), "content saved: the set of files is what it was");
        }

        /// <summary>T8: every way the set of files changes reaches the next Play.</summary>
        [Test]
        public void T8_AFileAddedDeletedMovedRenamedOrChangedOnDisk_TheNextPlayAnswersWhatIsThere()
        {
            BuildCatalog();
            NextPlay();
            Assume.That((Answer("a"), Answer("b"), Answer("Sub/c")), Is.EqualTo(("a.txt", "b.txt", "Sub/c.txt")));

            Write("added.txt");
            NextPlay();
            Assert.That(Answer("added"), Is.EqualTo("added.txt"), "added");

            AssetDatabase.DeleteAsset($"{k_Root}/added.txt");
            NextPlay();
            Assert.That(Answer("added"), Is.Null, "deleted");

            Assert.That(AssetDatabase.MoveAsset($"{k_Root}/b.txt", $"{k_Root}/Sub/b.txt"), Is.Empty);
            NextPlay();
            Assert.That((Answer("b"), Answer("Sub/b")), Is.EqualTo(((string)null, "Sub/b.txt")), "moved");

            Assert.That(AssetDatabase.RenameAsset($"{k_Root}/Sub/b.txt", "d"), Is.Empty);
            NextPlay();
            Assert.That((Answer("Sub/b"), Answer("Sub/d")), Is.EqualTo(((string)null, "Sub/d.txt")), "renamed");

            Assert.That(AssetDatabase.RenameAsset($"{k_Root}/Sub", "Moved"), Is.Empty);
            NextPlay();
            Assert.That((Answer("Sub/c"), Answer("Moved/c"), Answer("Moved/d")), Is.EqualTo(((string)null, "Moved/c.txt", "Moved/d.txt")), "its folder renamed");

            File.Delete($"{k_Root}/Moved/d.txt");
            File.Delete($"{k_Root}/Moved/d.txt.meta");
            File.WriteAllText($"{k_Root}/disk.txt", "written by another program");
            AssetDatabase.Refresh();
            NextPlay();
            Assert.That((Answer("Moved/d"), Answer("disk")), Is.EqualTo(((string)null, "disk.txt")), "deleted and written on disk, then a refresh");
            Assert.That(Answer("a"), Is.EqualTo("a.txt"), "the file nothing touched");
        }

        /// <summary>
        /// T7 · T10 · T13 in real Plays — this project enters Play Mode without a domain reload, so what is kept reaches the next one:
        /// a file deleted during a Play, and one made during it and deleted after, answer nothing in the next.
        /// </summary>
        [UnityTest, Timeout(240000)]
        public IEnumerator T10_FilesDeletedAndMadeDuringAPlay_TheNextPlayAnswersWhatIsThere_TheOneAfterKeepsTheFiles()
        {
            var profile = ContentBuildSettings.instance.Add("PlayCycle");
            profile.SourceRoot = k_Root;
            profile.OutputPath = k_Output;
            profile.Archive = ContentBuildSettings.ArchiveMode.None;
            profile.Catalogs = new[] { new ContentBuildSettings.CatalogEntry { CreateAt = $"{k_Generated}/PlayCycle_never.asset" } };
            ContentBuildSettings.instance.MarkDirty();

            yield return new EnterPlayMode();
            var before = KeptFiles();
            int dir = ContentService.RegisterDirectory(k_Output);
            var first = (ContentService.Contains("a"), ContentService.Contains("b"), ContentService.Contains("late"));
            AssetDatabase.DeleteAsset($"{k_Root}/b.txt");
            Write("late.txt");
            bool made = ContentService.Contains("late");
            ContentService.UnregisterDirectory(dir);
            yield return new ExitPlayMode();
            AssetDatabase.DeleteAsset($"{k_Root}/late.txt");

            yield return new EnterPlayMode();
            dir = ContentService.RegisterDirectory(k_Output);
            var second = (ContentService.Contains("a"), ContentService.Contains("b"), ContentService.Contains("late"));
            var indexed = (Answer("a"), Answer("b"), Answer("late"));   // Contains is false for a deleted file either way: it does not load
            var kept = KeptFiles();
            ContentService.UnregisterDirectory(dir);
            yield return new ExitPlayMode();

            yield return new EnterPlayMode();
            dir = ContentService.RegisterDirectory(k_Output);
            var third = (ContentService.Contains("a"), ContentService.Contains("b"), ContentService.Contains("late"));
            var keptAgain = KeptFiles();
            ContentService.UnregisterDirectory(dir);
            yield return new ExitPlayMode();

            Assert.That(before, Is.Null, "entering Play Mode alone reads nothing");
            Assert.That(first, Is.EqualTo((true, true, false)), "the first Play");
            Assert.That(made, Is.True, "a file made during the Play answers in it");
            Assert.That(second, Is.EqualTo((true, false, false)), "the next Play: one file deleted during the first, the other after it");
            Assert.That(indexed, Is.EqualTo(("a.txt", (string)null, (string)null)), "the next Play's index holds the files that are there");
            Assert.That(third, Is.EqualTo((true, false, false)), "the Play after, with nothing changed");
            Assert.That(kept, Is.Not.Null);
            Assert.That(keptAgain, Is.SameAs(kept), "with nothing changed the files are not read again");
        }
    }
}
