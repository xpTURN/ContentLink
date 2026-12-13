using System;
using System.IO;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.TestTools;
using xpTURN.ContentLink.Editor;
using Delivery = xpTURN.ContentLink.Editor.ContentBuildSettings.DeliveryMode;

namespace xpTURN.ContentLink.Tests.Editor
{
    /// <summary>Delivery modes against the real engine: the settings file, the player build's context and failure, and the content two profiles' builds share.</summary>
    [Category("Delivery")]
    public class DeliveryEditorTests
    {
        string m_Snapshot;
        static readonly System.Collections.Generic.List<string> s_Temp = new System.Collections.Generic.List<string>();   // the folders TempPath made: gone after each test

        [OneTimeSetUp] public void BuildContent() => DeliveryTestContent.Build();   // the PlayMode and player runs use these builds too
        [SetUp] public void AddProfiles() => m_Snapshot = DeliveryTestContent.Add();
        [TearDown]
        public void RestoreSettings()
        {
            DeliveryTestContent.Restore(m_Snapshot);
            foreach (var dir in s_Temp) try { Directory.Delete(dir, true); } catch (IOException) { }
            s_Temp.Clear();
        }

        static string TempPath(string name)
        {
            var dir = Path.Combine(Path.GetTempPath(), "ContentLinkDelivery-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            s_Temp.Add(dir);
            return Path.Combine(dir, name);
        }

        /// <summary>T3: a settings file written before delivery modes existed reads Manual; a value survives the round trip.</summary>
        [Test]
        public void T3_AFileWithoutTheField_ReadsManual()
        {
            var holder = ScriptableObject.CreateInstance<DeliverySettingsHolder>();
            holder.profiles = new[]
            {
                new ContentBuildSettings.Profile { Name = "A", Delivery = Delivery.BuiltInAndRemote },
                new ContentBuildSettings.Profile { Name = "B", Delivery = Delivery.Remote },
            };
            var path = TempPath("holder.asset");
            InternalEditorUtility.SaveToSerializedFileAndForget(new UnityEngine.Object[] { holder }, path, true);
            var text = File.ReadAllText(path);
            StringAssert.Contains("Delivery: 3", text);
            var back = InternalEditorUtility.LoadSerializedFileAndForget(path).OfType<DeliverySettingsHolder>().Single();
            Assert.That(back.profiles.Select(p => p.Delivery), Is.EqualTo(new[] { Delivery.BuiltInAndRemote, Delivery.Remote }));
            File.WriteAllLines(path, text.Split('\n').Where(l => !l.Contains("Delivery:")).ToArray());
            var old = InternalEditorUtility.LoadSerializedFileAndForget(path).OfType<DeliverySettingsHolder>().Single();
            Assert.That(old.profiles.Select(p => p.Delivery), Is.EqualTo(new[] { Delivery.Manual, Delivery.Manual }));
            UnityEngine.Object.DestroyImmediate(holder);
        }

        /// <summary>The player the delivery builds are for: they are built for the editor's active target.</summary>
        static BuildTarget PlayerTarget => EditorUserBuildSettings.activeBuildTarget;
        static string PlayerExtension => PlayerTarget == BuildTarget.StandaloneWindows64 ? ".exe" : PlayerTarget == BuildTarget.StandaloneOSX ? ".app" : "";

        static string Describe(object o)
        {
            var t = o.GetType();
            return o + " {" + string.Join(", ", t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Select(f => $"{f.Name}={f.GetValue(o)}")) + "}";
        }

        /// <summary>T14r: the real context takes the planned folders — expanded into their files, under ContentLink/&lt;profile&gt;/ — and nothing of Remote or Manual profiles.</summary>
        [Test]
        public void T14r_TheRealContext_TakesThePlannedFolders()
        {
            var ctor = typeof(BuildPlayerContext).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(BuildPlayerOptions) }, null);
            Assume.That(ctor, Is.Not.Null, "BuildPlayerContext(BuildPlayerOptions) is internal in 6000.6");
            var ctx = (BuildPlayerContext)ctor.Invoke(new object[] { new BuildPlayerOptions { target = PlayerTarget, locationPathName = TempPath("p" + PlayerExtension) } });
            new ContentPlayerBuild().PrepareForBuild(ctx);
            var added = typeof(BuildPlayerContext).GetProperty("StreamingAssets", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(ctx) as System.Collections.IEnumerable;
            Assume.That(added, Is.Not.Null, "the context's internal list of added files");
            var lines = added.Cast<object>().Select(Describe).ToArray();
            int Files(string p) => Directory.GetFiles(DeliveryTestContent.OutputOf(p), "*", SearchOption.AllDirectories).Length;
            int Added(string p) => lines.Count(l => l.Contains($"{ContentBuildSettings.PlayerFolder}/{p}/"));
            foreach (var p in new[] { DeliveryTestContent.Packed, DeliveryTestContent.Flat, DeliveryTestContent.Both })
                Assert.That(Added(p), Is.EqualTo(Files(p)), $"every file of '{p}' — {string.Join(" ; ", lines)}");
            Assert.That(lines.Any(l => l.Contains(DeliveryTestContent.Remote) || l.Contains(DeliveryTestContent.Engine)), Is.False);
        }

        /// <summary>T14p: a player build with a built-in profile the plan refuses fails where the report counts it, and says why.</summary>
        [Test]
        public void T14p_APlayerBuildWithARefusedProfile_Fails()
        {
            LogAssert.ignoreFailingMessages = true;   // the refused build logs its exception
            var stamp = Path.Combine(DeliveryTestContent.OutputOf(DeliveryTestContent.Flat), ContentBuildStamp.FileName);
            var kept = File.ReadAllText(stamp);
            var location = TempPath("refused" + PlayerExtension);
            File.Delete(stamp);
            BuildReport report;
            try { report = BuildPipeline.BuildPlayer(new BuildPlayerOptions { scenes = new[] { "Assets/Scenes/SampleScene.unity" }, locationPathName = location, target = PlayerTarget, options = BuildOptions.None }); }
            finally
            {
                File.WriteAllText(stamp, kept);
                Directory.Delete(Path.GetDirectoryName(location), true);
            }
            var messages = report.steps.SelectMany(s => s.messages).Select(m => m.content).ToArray();
            Assert.That(report.summary.result, Is.EqualTo(BuildResult.Failed));
            Assert.That(report.summary.totalErrors, Is.GreaterThanOrEqualTo(1));
            Assert.That(messages.Any(m => m.Contains($"'{DeliveryTestContent.Flat}' (BuiltIn)") && m.Contains("was built before its delivery was set")), Is.True, string.Join(" ‖ ", messages));
        }

        static void CopyDir(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
            foreach (var d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
        }

        static BuildReport BuildPlayerAt(string location) => BuildPipeline.BuildPlayer(new BuildPlayerOptions { scenes = new[] { "Assets/Scenes/SampleScene.unity" }, locationPathName = location, target = PlayerTarget, options = BuildOptions.None });

        static string[] Messages(BuildReport report) => report.steps.SelectMany(s => s.messages).Select(m => m.content).ToArray();

        /// <summary>IMP021 A10: a content build whose post-processor fails loses its stamp, and a real player build refuses the folder naming the failure.</summary>
        [Test]
        public void A10_APostProcessorThatFails_TheBuildIsNotShipped()
        {
            LogAssert.ignoreFailingMessages = true;   // the failed builds log their errors
            var flat = ContentBuildSettings.instance.Find(DeliveryTestContent.Flat);
            var output = DeliveryTestContent.OutputOf(DeliveryTestContent.Flat);
            var kept = TempPath("kept");
            CopyDir(output, kept);   // the build the other tests use
            var location = TempPath("a10" + PlayerExtension);
            try
            {
                flat.PostProcessors = new[] { typeof(FailingPostProcess21).FullName };
                var r = ContentBuildRunner.Build(flat, showProgress: false);
                Assert.That(r.Succeeded, Is.False, "the post-processor fails the build");
                Assert.That(File.Exists(Path.Combine(output, ContentBuildStamp.FileName)), Is.False, "the failed build's stamp is taken away");
                var report = BuildPlayerAt(location);
                var messages = Messages(report);
                Assert.That(report.summary.result, Is.EqualTo(BuildResult.Failed));
                Assert.That(messages.Any(m => m.Contains($"'{DeliveryTestContent.Flat}' (BuiltIn)") && m.Contains("its last build failed")), Is.True, string.Join(" ‖ ", messages));
            }
            finally
            {
                if (Directory.Exists(output)) Directory.Delete(output, true);
                CopyDir(kept, output);
                Directory.Delete(Path.GetDirectoryName(kept), true);
                Directory.Delete(Path.GetDirectoryName(location), true);
            }
        }

        /// <summary>IMP021 A11: a profile whose archive mode changed after its last build is refused by a real player build.</summary>
        [Test]
        public void A11_AnArchiveModeChangedWithoutARebuild_IsRefused()
        {
            LogAssert.ignoreFailingMessages = true;
            var flat = ContentBuildSettings.instance.Find(DeliveryTestContent.Flat);
            flat.Archive = ContentBuildSettings.ArchiveMode.Packed;
            flat.Compression = ContentBuildSettings.CompressionKind.LZ4;
            var location = TempPath("a11" + PlayerExtension);
            BuildReport report;
            try { report = BuildPlayerAt(location); }
            finally { Directory.Delete(Path.GetDirectoryName(location), true); }
            var messages = Messages(report);
            Assert.That(report.summary.result, Is.EqualTo(BuildResult.Failed));
            Assert.That(messages.Any(m => m.Contains($"'{DeliveryTestContent.Flat}' (BuiltIn)") && m.Contains("was built as None, the profile is Packed")), Is.True, string.Join(" ‖ ", messages));
        }

        /// <summary>IMP021 A12: the engine's JsonUtility reads a stamp without the archive field as "" (the harness stub does the same).</summary>
        [Test]
        public void A12_AStampWithoutTheArchiveField_ReadsEmpty()
        {
            var json = JsonUtility.ToJson(new ContentBuildStamp { Profile = "x", Archive = "Packed" });
            var without = System.Text.RegularExpressions.Regex.Replace(json, "\"Archive\":\"[^\"]*\",?", "");
            Assert.That(without.Contains("Archive"), Is.False, without);
            Assert.That(JsonUtility.FromJson<ContentBuildStamp>(without).Archive, Is.EqualTo(""));
            Assert.That(JsonUtility.FromJson<ContentBuildStamp>(json).Archive, Is.EqualTo("Packed"));
        }

        /// <summary>T20: a build reports what other profiles' last builds carry too — flat and packed outputs by name, byte for byte; the catalog's own files are left out; an engine archive is not compared.</summary>
        [Test]
        public void T20_ABuildReportsWhatOtherProfilesBuildsCarry()
        {
            var r = ContentBuildRunner.Build(ContentBuildSettings.instance.Find(DeliveryTestContent.Remote), showProgress: false);
            Assert.That(r.Succeeded, Is.True, string.Join(" | ", r.Errors));
            var byProfile = r.Duplicates.ToDictionary(d => d.Profile);
            Assert.That(byProfile.TryGetValue(DeliveryTestContent.Both, out var withD), Is.True, "D's prefabs use the same outside material");
            Assert.That(withD.Files, Is.EqualTo(6), "the shader's three files, the material, the texture and its stream");
            Assert.That(byProfile.TryGetValue(DeliveryTestContent.Packed, out var withA), Is.True, "A's material uses the same shader");
            Assert.That(withA.Files, Is.EqualTo(3), "the shader's three files");
            Assert.That(withA.Bytes, Is.GreaterThan(0).And.LessThan(withD.Bytes));
            Assert.That(byProfile.ContainsKey(DeliveryTestContent.Flat), Is.False, "B shares only what every small catalog holds — left out");
            Assert.That(withD.Likely, Is.SupersetOf(new[] { "Assets/TestShared/Materials/Outside.mat", "Assets/TestShared/Textures/outside.png" }));
            Assert.That(withD.Likely.Any(l => l.EndsWith("/Unlit.shader", StringComparison.Ordinal)), Is.True);
            Assert.That(withD.Likely.Any(l => l.EndsWith(".cs", StringComparison.Ordinal)), Is.False);
            Assert.That(r.NotCompared, Does.Contain(DeliveryTestContent.Engine));
        }

        /// <summary>T20b: a built-in shader is carried by every directory that uses it — counted though no asset path names it.</summary>
        [Test]
        public void T20b_ABuiltInShader_IsCounted()
        {
            var s = ContentBuildSettings.instance;
            ContentBuildSettings.Profile Z(string name, string root)
            {
                var p = s.Add(name);
                p.SourceRoot = root; p.OutputPath = DeliveryTestContent.OutputOf(name);
                p.Archive = ContentBuildSettings.ArchiveMode.None; p.Compression = ContentBuildSettings.CompressionKind.Uncompressed;
                p.Catalogs = new[] { new ContentBuildSettings.CatalogEntry { CreateAt = $"{TestContentBuild.GeneratedFolder}/Delivery_{name}.asset" } };
                return p;
            }
            var z1 = Z("DlvZ1", "Assets/TestDelivery/Z");
            var z2 = Z("DlvZ2", "Assets/TestDelivery/Z2");
            Assert.That(ContentBuildRunner.Build(z1, showProgress: false).Succeeded, Is.True);
            var r = ContentBuildRunner.Build(z2, showProgress: false);
            var d = r.Duplicates.FirstOrDefault(x => x.Profile == "DlvZ1");
            Assert.That(d, Is.Not.Null);
#if UNITY_6000_7_OR_NEWER
            const int least = 60_000;    // 90,876 B on 6000.7
#else
            const int least = 100_000;   // 154,708 B on 6000.6
#endif
            Assert.That(d.Bytes, Is.GreaterThan(least), "the Standard shader is built into each directory");
            Assert.That(d.Likely, Is.EqualTo(new[] { "Assets/TestShared/Materials/Standard.mat" }), "no asset path names a built-in shader");
        }
    }

    /// <summary>IMP021 A10: a post-processor that fails.</summary>
    public sealed class FailingPostProcess21 : IContentBuildPostProcess
    {
        public void OnBuilt(ContentBuildResult result) => throw new InvalidOperationException("IMP021 A10: the post-processor fails");
    }
}
