using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Unity.Content;
using Unity.IO.Archive;
using Unity.Loading;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace xpTURN.ContentLink.Tests
{
    /// <summary>
    /// Unregistering a locale while the base's assets are held. TestContent/G is the base, G.ko and G.ja its overlays; a material of
    /// each overlay uses the base's Icons/shared, so their directories carry that texture's file. From 6000.7 on the engine serves
    /// the base's name from the directory registered last and destroys the object with it (T24): ContentLink keeps the directory
    /// registered until such assets are released. Up to 6000.6 it goes at once. Built directories only.
    /// </summary>
    [PrebuildSetup(TestContent.BuildHook)]
    [Category("SharedUnload")]
    public class SharedUnloadTests
    {
#if UNITY_6000_7_OR_NEWER
        const bool k_Shared = true;
#else
        const bool k_Shared = false;
#endif

        ContentScope m_Scope;
        readonly List<int> m_Dirs = new();
        readonly List<ContentService.ReleasingInfo> m_Releasing = new();

        [SetUp]
        public void Before()
        {
            TestUtil.RestoreStatics();
            m_Scope = ContentScope.Root.CreateChild("SharedUnload");
        }

        [UnityTearDown]
        public IEnumerator After()
        {
            m_Scope.Dispose();
            TestUtil.RestoreStatics();
            for (int i = 0; i < 30 && ContentService.LoadedSceneCount != 0; ++i) yield return null;
            for (int i = 0; i < 10 && ContentService.LiveAssetCount != 0; ++i) { ContentService.Collect(); yield return null; }
            for (int i = m_Dirs.Count - 1; i >= 0; --i) ContentService.UnregisterDirectory(m_Dirs[i], force: true);
            m_Dirs.Clear();
            if (Directory.Exists(Temp)) Directory.Delete(Temp, true);
            Assert.That(ContentService.LiveAssetCount, Is.EqualTo(0), "live assets remain after the test");
            Assert.That(Releasing(), Is.Empty, "directories remain with the engine after the test");
        }

        static string Temp => Path.Combine(Application.temporaryCachePath, "ContentLinkTests", "SharedUnload");
        static void CopyDir(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
            foreach (var d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
        }

        int Register(string name) { int d = ContentService.RegisterDirectory(TestContent.Dir(name)); m_Dirs.Add(d); return d; }
        string[] Releasing() { ContentService.SnapshotReleasing(m_Releasing); return m_Releasing.Select(r => Path.GetFileName(r.Path)).ToArray(); }
        static int EngineDirectories => ContentLoadManager.GetContentDirectories().Length;
        static async Task Frames(int n) { for (int i = 0; i < n; ++i) await TestUtil.NextFrame(); }

        /// <summary>T14: a base texture loaded while the locale is registered outlives the locale, whether or not an asset of the locale used it.</summary>
        [Test, Timeout(30000)]
        public async Task T14_ABaseTexture_OutlivesTheLocale([Values(false, true)] bool localeUsesIt)
        {
            Register("G"); int ko = Register("G.ko");
            var shared = await m_Scope.LoadAsync<Texture2D>("Icons/shared");
            if (localeUsesIt)
            {
                var localized = m_Scope.CreateChild("Localized");
                var banner = await localized.LoadAsync<Material>("Materials/Banner");
                Assert.That(banner != null && banner.GetTexture("_BaseMap") != null, Is.True, "the locale's material");
                localized.Dispose();
            }
            Assert.That(ContentService.UnregisterDirectory(ko), Is.True, "nothing of the locale is held");
            await Frames(8);
            Assert.That(shared != null && shared.width == 256, Is.True, "the base texture is alive");
            Assert.That(ContentService.Contains("Materials/Banner"), Is.False, "the locale's names are gone");
            Assert.That(Releasing(), Is.EqualTo(k_Shared ? new[] { "G.ko" } : new string[0]));
        }

        /// <summary>T15: what a base material and a base scene use comes from the base's own directory, so it outlives the locale without being held by name.</summary>
        [Test, Timeout(30000)]
        public async Task T15_WhatABaseMaterialAndABaseSceneUse_OutlivesTheLocale()
        {
            Register("G"); int ko = Register("G.ko");
            var material = await m_Scope.LoadAsync<Material>("Materials/Base");
            var scene = await m_Scope.LoadSceneAsync("Scenes/World");
            var quad = scene.GetRootGameObjects().Single().GetComponent<MeshRenderer>();
            Assert.That(ContentService.UnregisterDirectory(ko), Is.True);
            await Frames(8);
            foreach (var m in new[] { material, quad.sharedMaterial })
                Assert.That(m != null && m.GetTexture("_BaseMap") != null && m.shader != null && m.shader.isSupported, Is.True, "material, texture and shader");
            Assert.That(quad.GetComponent<MeshFilter>().sharedMesh != null, Is.True, "mesh");
        }

        /// <summary>T16: README's SwitchLocale, ko → ja → ko → none, with base assets held throughout — and on from a locale that does not register.</summary>
        [Test, Timeout(60000)]
        public async Task T16_SwitchLocale_KoJaKo()
        {
            Register("G"); int locale = Register("G.ko");
            var localized = ContentScope.Root.CreateChild("Localized");
            try
            {
                bool SwitchLocale(string code)
                {
                    localized.Dispose();
                    if (locale >= 0 && !ContentService.UnregisterDirectory(locale)) return false;
                    locale = -1;
                    locale = code == null ? -1 : Register("G." + code);
                    localized = ContentScope.Root.CreateChild("Localized");
                    return true;
                }
                var shared = await m_Scope.LoadAsync<Texture2D>("Icons/shared");
                var material = await m_Scope.LoadAsync<Material>("Materials/Base");
                foreach (var (code, width) in new[] { ("ja", 8), ("ko", 32), ("ja", 8), (null, 16) })
                {
                    Assert.That(SwitchLocale(code), Is.True, $"switch to {code ?? "the base"}");
                    var flag = await localized.LoadAsync<Texture2D>("Icons/flag");
                    if (code != null)
                    {
                        var banner = await localized.LoadAsync<Material>(code == "ko" ? "Materials/Banner" : "Materials/BannerJa");
                        Assert.That(banner != null && banner.GetTexture("_BaseMap") != null, Is.True, $"{code}: its material and the texture it shares");
                    }
                    await Frames(4);
                    Assert.That(flag != null ? flag.width : -1, Is.EqualTo(width), $"{code ?? "the base"}: its flag");
                    Assert.That(shared != null && material != null && material.GetTexture("_BaseMap") != null, Is.True, $"{code ?? "the base"}: the base's assets are alive");
                    Assert.That(Releasing().Length, Is.LessThanOrEqualTo(2), "never more than the locales there are");
                }
                Assert.That(SwitchLocale("ko"), Is.True);
                LogAssert.ignoreFailingMessages = true;
                Assert.Catch(() => SwitchLocale("none"), "no such folder");
                LogAssert.ignoreFailingMessages = false;
                Assert.That(SwitchLocale("ja"), Is.True, "switch on from a locale that did not register");
                var last = await localized.LoadAsync<Texture2D>("Icons/flag");
                Assert.That(last != null ? last.width : -1, Is.EqualTo(8));
            }
            finally { localized.Dispose(); }
        }

        /// <summary>T17: the Collect after the last holder's release lets the engine have the directory back — and a packed one's archives.</summary>
        [Test, Timeout(60000)]
        public async Task T17_TheLastRelease_LetsTheDirectoryGo([Values(false, true)] bool packed)
        {
            var folder = packed ? Path.Combine(TestContent.Root, "Runner", "PackedKo") : TestContent.Dir("G.ko");
            if (packed && !File.Exists(Path.Combine(folder, ContentArchives.IndexFile)))
                Assert.Ignore("Runner/PackedKo is missing — run the EditMode test ContentArchivePackerTests.T17 first");
            int Mounted() => packed ? ArchiveFileInterface.GetMountedArchives(ContentNamespace.GetOrCreateNamespace(ContentArchives.NamespaceFor(folder))).Length : 0;
            Register("G");
            int before = EngineDirectories;
            int ko;
            if (packed) { ko = await ContentService.RegisterPackedDirectoryAsync(folder); m_Dirs.Add(ko); } else ko = Register("G.ko");
            int mounted = Mounted();
            var shared = ContentService.Acquire<Texture2D>("Icons/shared");
            var texture = shared.Asset;
            Assert.That(ContentService.UnregisterDirectory(ko), Is.True);
            await Frames(4);
            Assert.That(texture != null, Is.True, "alive");
            Assert.That(EngineDirectories, Is.EqualTo(k_Shared ? before + 1 : before), "with the engine while held");
            Assert.That(Mounted(), Is.EqualTo(k_Shared ? mounted : 0), "its archives while held");
            shared.Dispose();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            ContentService.Collect();
            watch.Stop();
            Assert.That(EngineDirectories, Is.EqualTo(before), "let go in that Collect");
            Assert.That(Mounted(), Is.EqualTo(0), "unmounted in that Collect");
            Assert.That(Releasing(), Is.Empty);
            await Frames(2);
            Assert.That(texture == null, Is.True, "unloaded");
            Debug.Log($"[ContentLink.Tests] T17 packed={packed}: {mounted} archive(s) · that Collect took {watch.Elapsed.TotalMilliseconds:F2} ms");
        }

        /// <summary>T42: an update of the locale — a build of the same name in another folder — registers right after the last holder's release, in the same frame.</summary>
        [Test, Timeout(60000)]
        public async Task T42_AnUpdate_RegistersInTheFrameOfTheLastRelease([Values(false, true)] bool packed, [Values(0, 5)] int delay)
        {
            var folder = packed ? Path.Combine(TestContent.Root, "Runner", "PackedKo") : TestContent.Dir("G.ko");
            if (packed && !File.Exists(Path.Combine(folder, ContentArchives.IndexFile)))
                Assert.Ignore("Runner/PackedKo is missing — run the EditMode test ContentArchivePackerTests.T17 first");
            var update = Path.Combine(Temp, Path.GetFileName(folder));
            CopyDir(folder, update);
            async Task<int> RegisterAt(string path) { int d = packed ? await ContentService.RegisterPackedDirectoryAsync(path) : ContentService.RegisterDirectory(path); m_Dirs.Add(d); return d; }
            Register("G");
            int before = EngineDirectories, ko = await RegisterAt(folder);
            ContentService.ReleaseDelayFrames = delay;
            var shared = ContentService.Acquire<Texture2D>("Icons/shared");
            Assert.That(ContentService.UnregisterDirectory(ko), Is.True);
            await Frames(2);
            Assert.That(Releasing().Length, Is.EqualTo(k_Shared ? 1 : 0), "kept while held");
            int frame = Time.frameCount;
            shared.Dispose();
            var registering = RegisterAt(update);
            Assert.That(Releasing(), Is.Empty, "the old one is let go of first");
            Assert.That(Time.frameCount, Is.EqualTo(frame), "in the same frame");
            Assert.That(await registering, Is.GreaterThan(ko), "the update registers");
            Assert.That(EngineDirectories, Is.EqualTo(before + 1));
            var flag = await m_Scope.LoadAsync<Texture2D>("Icons/flag");
            var again = await m_Scope.LoadAsync<Texture2D>("Icons/shared");
            await Frames(4);
            Assert.That(flag != null ? flag.width : -1, Is.EqualTo(32), "the update's flag");
            Assert.That(again != null ? again.width : -1, Is.EqualTo(256), "the base's texture");
        }

        /// <summary>T24: the engine alone — what ContentLink's rule stands on. An asset loaded by the base's id while the locale is registered dies with it from 6000.7 on; what a base material uses does not.</summary>
        [Test, Timeout(30000)]
        public async Task T24_TheEngineAlone_AnAssetDiesWithTheLocale_ItsDependenciesDoNot()
        {
            var dirs = new List<ContentDirectoryHandle>();
            Loadable<Object> shared = null, material = null;
            bool sharedLives, materialLives;
            try
            {
                dirs.Add(ContentLoadManager.RegisterContentDirectory(TestContent.Dir("G")));
                dirs.Add(ContentLoadManager.RegisterContentDirectory(TestContent.Dir("G.ko")));
                Loadable<Object> Of(string name) => new(ContentLoadManager.GetRootAssets<ContentCatalog>(dirs[0]).SelectMany(c => c.Entries).First(e => e.name == name).id);
                shared = Of("Icons/shared"); material = Of("Materials/Base");
                await shared.LoadAsync(); await material.LoadAsync();
                Assert.That(shared.Target != null && material.Target != null, Is.True, "both load");
                ContentLoadManager.UnregisterContentDirectory(dirs[1]); dirs.RemoveAt(1);
                await Frames(8);
                sharedLives = shared.Target != null;
                materialLives = material.Target is Material m && m != null && m.GetTexture("_BaseMap") != null && m.shader != null;
            }
            finally
            {
                shared?.Release(); material?.Release();
                for (int i = dirs.Count - 1; i >= 0; --i) ContentLoadManager.UnregisterContentDirectory(dirs[i]);
            }
            Assert.That(sharedLives, Is.EqualTo(!k_Shared), "the texture the locale carries too");
            Assert.That(materialLives, Is.True, "the base material and its texture");
        }

        /// <summary>T25: assets loaded before the locale was registered do not hold it.</summary>
        [Test, Timeout(30000)]
        public async Task T25_AssetsLoadedBeforeTheLocale_DoNotHoldIt()
        {
            Register("G");
            var shared = await m_Scope.LoadAsync<Texture2D>("Icons/shared");
            int before = EngineDirectories;
            int ko = Register("G.ko");
            Assert.That(ContentService.UnregisterDirectory(ko), Is.True);
            Assert.That(EngineDirectories, Is.EqualTo(before), "gone at once");
            await Frames(8);
            Assert.That(shared != null, Is.True, "the base texture is alive");
        }
    }
}
