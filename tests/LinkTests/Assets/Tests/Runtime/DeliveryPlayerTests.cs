using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace xpTURN.ContentLink.Tests
{
    /// <summary>T17 · T18 · T19 in a player the player build made: the built-in profiles are at StreamingAssets/ContentLink/&lt;profile&gt;, a remote one is not.</summary>
    [PrebuildSetup(DeliveryContent.Hook)]
    [PostBuildCleanup(DeliveryContent.Hook)]
    [Category("Delivery")]
    public class DeliveryPlayerTests
    {
        ContentScope m_Scope;
        readonly List<int> m_Dirs = new();

        [SetUp]
        public void Prepare()
        {
            if (Application.isEditor) Assert.Ignore("the editor has no player StreamingAssets/ContentLink — it finds a built-in profile in its output (DeliverySimulationTests): the player run checks this");
            m_Scope = ContentScope.Root.CreateChild("DeliveryPlayer");
        }

        /// <summary>These directories carry what the test content directories carry (the same roots): they leave before the next test registers its own.</summary>
        [UnityTearDown]
        public IEnumerator Release()
        {
            m_Scope?.Dispose();
            for (int i = 0; i < 10 && ContentService.LiveAssetCount != 0; ++i) { ContentService.Collect(); yield return null; }
            foreach (var d in m_Dirs) if (!ContentService.UnregisterDirectory(d)) ContentService.UnregisterDirectory(d, force: true);
            m_Dirs.Clear();
        }

        int Keep(int dir) { if (dir >= 0) m_Dirs.Add(dir); return dir; }

        [Test]
        public async Task T17a_APackedBuiltInProfile_RegistersAndLoads()
        {
            var dir = ContentRemote.BuiltInDirectoryOf(DeliveryContent.Packed);
            Assert.That(dir, Is.EqualTo(Path.Combine(Application.streamingAssetsPath, "ContentLink", DeliveryContent.Packed)));
            Assert.That(Keep(await ContentService.RegisterPackedDirectoryAsync(dir)), Is.GreaterThanOrEqualTo(0));
            Assert.That(await m_Scope.LoadAsync<GameObject>("Prefabs/Plain"), Is.Not.Null);
        }

        [Test]
        public async Task T17b_AFlatBuiltInProfile_WithItsStamp_RegistersAndLoads()
        {
            var dir = ContentRemote.BuiltInDirectoryOf(DeliveryContent.Flat);
            Assert.That(File.Exists(Path.Combine(dir, "ContentLinkBuild.json")), Is.True, "the stamp ships with the build");
            Assert.That(Keep(ContentService.RegisterDirectory(dir)), Is.GreaterThanOrEqualTo(0));
            Assert.That(await m_Scope.LoadAsync<Texture2D>("Icons/other"), Is.Not.Null);
        }

        [Test]
        public async Task T18_BuiltInAndRemote_WithNoServer_CopiesTheShippedBuild()
        {
            LogAssert.ignoreFailingMessages = true;   // the unreachable server is reported
            var cache = Path.Combine(Application.temporaryCachePath, "DeliveryT18");
            if (Directory.Exists(cache)) Directory.Delete(cache, true);
            var remote = await ContentRemote.CheckAsync(DeliveryContent.Both, "http://127.0.0.1:9/never",
                new ContentRemoteOptions { CacheRoot = cache, BuiltInDirectory = ContentRemote.BuiltInDirectoryOf(DeliveryContent.Both) });
            Assert.That(remote.Source, Is.EqualTo(ContentRemoteSource.BuiltIn), remote.Error);
            Assert.That(await remote.DownloadAsync(), Is.True, remote.Error);
            Assert.That(Keep(await ContentService.RegisterPackedDirectoryAsync(remote.CacheDirectory)), Is.GreaterThanOrEqualTo(0));
            Assert.That(await m_Scope.LoadAsync<GameObject>("Prefabs/OutsideA"), Is.Not.Null);
        }

        [Test]
        public void T19_ARemoteProfile_IsNotInThePlayer()
        {
            Assert.That(Directory.Exists(ContentRemote.BuiltInDirectoryOf(DeliveryContent.Remote)), Is.False);
            Assert.That(Directory.Exists(ContentRemote.BuiltInDirectoryOf(DeliveryContent.Engine)), Is.False, "a Manual profile is not shipped by the player build");
        }
    }
}
