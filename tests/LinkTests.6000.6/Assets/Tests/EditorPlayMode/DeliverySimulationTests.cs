using System.Collections;
using System.IO;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using xpTURN.ContentLink.Editor;

namespace xpTURN.ContentLink.Tests.EditorPlay
{
    /// <summary>T10 · T11: in the editor a profile the player build ships is found in its output — served by the simulation, or its real build.</summary>
    [PrebuildSetup(DeliveryContent.Hook)]
    [PostBuildCleanup(DeliveryContent.Hook)]
    [Category("Delivery")]
    public class DeliverySimulationTests
    {
        string m_Snapshot;
        bool m_EnabledWas;
        int m_Dir = -1;
        ContentScope m_Scope;

        [SetUp]
        public void Prepare()
        {
            m_Snapshot = EditorJsonUtility.ToJson(ContentBuildSettings.instance);
            AddProfiles();
            m_EnabledWas = ContentLinkSimulation.Enabled;
            ContentLinkSimulation.Drop();
            m_Scope = ContentScope.Root.CreateChild("Delivery");
        }

        /// <summary>The prebuild hook has added them for the run; a run that started without it gets them here (the editor assembly is not referenced).</summary>
        static void AddProfiles()
        {
            var s = ContentBuildSettings.instance;
            void Ensure(string name, ContentBuildSettings.DeliveryMode delivery)
            {
                var p = s.Find(name);
                Assume.That(p, Is.Not.Null, $"'{name}' is added by the prebuild hook ({DeliveryContent.Hook})");
                Assume.That(p.Delivery, Is.EqualTo(delivery));
            }
            Ensure(DeliveryContent.Packed, ContentBuildSettings.DeliveryMode.BuiltIn);
            Ensure(DeliveryContent.Both, ContentBuildSettings.DeliveryMode.BuiltInAndRemote);
        }

        [UnityTearDown]
        public IEnumerator Cleanup()
        {
            m_Scope.Dispose();
            for (int i = 0; i < 10 && ContentService.LiveAssetCount != 0; ++i) { ContentService.Collect(); yield return null; }
            if (m_Dir >= 0 && !ContentService.UnregisterDirectory(m_Dir)) ContentService.UnregisterDirectory(m_Dir, force: true);
            m_Dir = -1;
            TestUtil.RestoreStatics();
            ContentLinkSimulation.Drop();
            ContentLinkSimulation.Enabled = m_EnabledWas;
            EditorJsonUtility.FromJsonOverwrite(m_Snapshot, ContentBuildSettings.instance);
            ContentBuildSettings.instance.MarkDirty();
            ContentLinkEditorUtility.Invalidate();
        }

        [Test]
        public async Task T10a_SimulationOn_ServesTheBuiltInProfileFromTheProject()
        {
            ContentLinkSimulation.Enabled = true; TestUtil.SetSimulation(true);
            var dir = ContentRemote.BuiltInDirectoryOf(DeliveryContent.Packed);
            Assert.That(dir, Is.EqualTo($"Build/DeliveryTests/{DeliveryContent.Packed}"));
            m_Dir = await ContentService.RegisterPackedDirectoryAsync(dir);
            var go = await m_Scope.LoadAsync<GameObject>("Prefabs/Plain");
            Assert.That(go, Is.Not.Null);
            Assert.That(AssetDatabase.Contains(go), Is.True, "served from the project");
        }

        [Test]
        public async Task T10b_SimulationOff_RegistersTheRealBuild()
        {
            ContentLinkSimulation.Enabled = false; TestUtil.SetSimulation(false);
            m_Dir = await ContentService.RegisterPackedDirectoryAsync(ContentRemote.BuiltInDirectoryOf(DeliveryContent.Packed));
            Assert.That(m_Dir, Is.GreaterThanOrEqualTo(0));
            var go = await m_Scope.LoadAsync<GameObject>("Prefabs/Plain");
            Assert.That(go, Is.Not.Null);
            Assert.That(AssetDatabase.Contains(go), Is.False, "loaded from the built directory");
        }

        [Test]
        public async Task T11_SimulationOff_BuiltInAndRemote_CopiesTheOutput_WhenNoServer()
        {
            ContentLinkSimulation.Enabled = false; TestUtil.SetSimulation(false);
            LogAssert.ignoreFailingMessages = true;   // the unreachable server is reported
            var cache = Path.Combine(Application.temporaryCachePath, "DeliveryT11");
            if (Directory.Exists(cache)) Directory.Delete(cache, true);
            var remote = await ContentRemote.CheckAsync(DeliveryContent.Both, "http://127.0.0.1:9/never",
                new ContentRemoteOptions { CacheRoot = cache, BuiltInDirectory = ContentRemote.BuiltInDirectoryOf(DeliveryContent.Both) });
            Assert.That(remote.Source, Is.EqualTo(ContentRemoteSource.BuiltIn), remote.Error);
            Assert.That(await remote.DownloadAsync(), Is.True, remote.Error);
            m_Dir = await ContentService.RegisterPackedDirectoryAsync(remote.CacheDirectory);
            var go = await m_Scope.LoadAsync<GameObject>("Prefabs/OutsideA");
            Assert.That(go, Is.Not.Null);
        }
    }
}
