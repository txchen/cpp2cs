using Cpp2Cs.Assets;
using Xunit;

namespace Cpp2Cs.Tests;

public class ScriptIndexTests
{
    [Fact]
    public void HashScriptNameAcrossTwoBlocks() => Assert.Equal(-1603614870, ScriptFileId.For(new string('A', 50), "Beacon"));

    [Fact]
    public void ResolvePackageReferencesWithoutImportingPackageScripts()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string project = Path.Combine(root, "project");
            Directory.CreateDirectory(Path.Combine(project, "Assets"));
            string packages = Directory.CreateDirectory(Path.Combine(project, "Packages", "sample")).FullName;
            string cache = Directory.CreateDirectory(Path.Combine(project, "Library", "PackageCache", "sample")).FullName;
            string source = new('1', 32), library = new('2', 32), orphan = new('3', 32);
            File.WriteAllText(Path.Combine(packages, "Relay.cs"), "class Relay {}");
            File.WriteAllText(Path.Combine(packages, "Relay.cs.meta"), $"guid: {source}\n");
            File.WriteAllText(Path.Combine(packages, "Absent.cs.meta"), $"guid: {orphan}\n");
            File.WriteAllText(Path.Combine(cache, "Utility.dll.meta"), $"guid: {library}\n");
            var index = ScriptIndex.Load(project, [], null, null, null);
            string Ref(string guid, int id, int type) => $"  script: {{fileID: {id}, guid: {guid}, type: {type}}}";
            string yaml = string.Join('\n', Ref(source, 11500000, 3), Ref(library, -7, 3), Ref(orphan, 11500000, 3), Ref(new string('4', 32), 11500000, 2));
            Assert.Equal(orphan, Assert.Single(index.Missing(yaml)));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BindEscapedNamespaceAndOriginalGenericFilename(bool copyCode)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string raw = Path.Combine(root, "raw"), stage = Path.Combine(root, "stage");
            string assets = Directory.CreateDirectory(Path.Combine(raw, "Assets")).FullName;
            string original = Path.Combine(assets, "Container.cs");
            string declaration = "namespace @event . @class;\nclass Container<T> {}\n";
            string previous = new('1', 32), target = new('2', 32);
            File.WriteAllText(original, declaration);
            File.WriteAllText(original + ".meta", $"guid: {previous}\n");
            string map = Path.Combine(root, "map.json");
            Reports.Save(map, new ScriptIdentityMap(1, [new("Sample.dll", "event.class", "Container`1", target, 11500000)]));
            string code = Directory.CreateDirectory(Path.Combine(root, "code")).FullName;
            File.WriteAllText(Path.Combine(code, "Container`1.cs"), declaration + "// Recovered.\n");
            AssetPaths.CopyProject(raw, stage);
            var index = ScriptIndex.Load(raw, AssetPaths.ProjectFiles(raw), map, copyCode ? code : null, stage);
            string yaml = $"m_Script: {{fileID: 11500000, guid: {previous}, type: 3}}";
            Assert.Equal(yaml.Replace(previous, target), index.Repair(yaml));
            string otherType = yaml.Replace("type: 3", "type: 2");
            Assert.Equal(otherType, index.Repair(otherType));
            string result = Assert.Single(Directory.EnumerateFiles(stage, "*.cs", SearchOption.AllDirectories));
            Assert.Equal(copyCode, File.ReadAllText(result).Contains("Recovered"));
            Assert.Contains(target, File.ReadAllText(result + ".meta"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("{}")]
    public void RejectInvalidAssemblyDefinition(string content)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string raw = Path.Combine(root, "project"), output = Path.Combine(root, "out");
            Directory.CreateDirectory(Path.Combine(raw, "Assets"));
            string code = Directory.CreateDirectory(Path.Combine(root, "code")).FullName;
            File.WriteAllText(Path.Combine(code, "Simulation.asmdef"), content);
            Assert.Equal(1, Program.Main(["repair-assets", "--raw", raw, "--out", output, "--code", code]));
            Assert.False(Directory.Exists(output));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("clip.anim", "    binding: {path: 0, script")]
    [InlineData("object.prefab", "  m_Script")]
    public void RemapOnlyTheScriptReference(string name, string field)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const string library = "aaaaaaaabbbbbbbbccccccccdddddddd", script = "11111111222222223333333344444444";
            string project = Path.Combine(root, "project"), assets = Directory.CreateDirectory(Path.Combine(project, "Assets")).FullName;
            string meta = Path.Combine(assets, "Simulation.dll.meta");
            File.WriteAllText(meta, $"guid: {library}\n");
            string map = Path.Combine(root, "map.json");
            Reports.Save(map, new ScriptIdentityMap(1, [new("Simulation.dll", "Samples", "Beacon", script, 11500000)]));
            string code = Directory.CreateDirectory(Path.Combine(root, "code")).FullName;
            string source = Path.Combine(code, "Beacon.cs");
            File.WriteAllText(source, "namespace Samples; class Beacon {}\n");
            string output = Path.Combine(root, "output");
            string input = $"{{fileID: -499101315, guid: {library}, type: 3}}";
            string scriptGuid = script;
            string target = $"{{fileID: 11500000, guid: {script}, type: 3}}";
            string path = Path.Combine(assets, name);
            string end = name.EndsWith(".anim") ? "}" : "";
            File.WriteAllText(path, $"{field}: {input}{end}\r\n  other: {input}\r\n");
            string yaml = File.ReadAllText(path);
            var audit = ScriptIndex.Load(project, [meta, path], map, code, null);
            Assert.Empty(audit.Missing(yaml));
            Assert.Equal(yaml, audit.Repair(yaml));
            Assert.Single(audit.Missing(yaml.Replace(library, script)));
            string originalSource = Path.Combine(assets, "Beacon.cs");
            File.WriteAllText(originalSource, "namespace Samples; class Beacon { int oldValue; }\n");
            const string previous = "22221111444433336666555588887777";
            File.WriteAllText(originalSource + ".meta", $"guid: {previous}\n");
            string definition = Path.Combine(code, "Simulation.asmdef");
            File.WriteAllText(definition, "{\"name\":\"Simulation\"}");
            bool codeOnly = name.EndsWith(".anim");
            if (codeOnly) scriptGuid = Reports.Hash(System.Text.Encoding.UTF8.GetBytes("cpp2cs.script.v1\0Simulation.dll\0Samples\0Beacon"))[..32];
            target = $"{{fileID: 11500000, guid: {scriptGuid}, type: 3}}";
            var projectFiles = AssetPaths.ProjectFiles(project);
            string mapStage = Path.Combine(root, "map-stage");
            AssetPaths.CopyProject(project, mapStage);
            var mapOnly = ScriptIndex.Load(project, projectFiles, map, null, mapStage);
            string previousRef = $"m_Script: {{fileID: 11500000, guid: {previous}, type: 3}}";
            Assert.Contains(script, mapOnly.Repair(previousRef));
            Assert.Contains(script, File.ReadAllText(Path.Combine(mapStage, "Assets", "Beacon.cs.meta")));
            Assert.Contains(previous, File.ReadAllText(originalSource + ".meta"));
            AssetPaths.CopyProject(project, output);
            var index = ScriptIndex.Load(project, projectFiles, codeOnly ? null : map, code, output);
            Assert.Equal($"m_Script: {target}", index.Repair($"m_Script: {{fileID: 11500000, guid: {previous}, type: 3}}"));
            Assert.True(File.Exists(Path.Combine(output, "Assets", "Scripts", "Simulation.asmdef")));
            string repaired = index.Repair(yaml);
            Assert.Equal($"{field}: {target}{end}\r\n  other: {input}\r\n", repaired);
            Assert.Empty(index.Missing(repaired));
            string copy = Assert.Single(Directory.EnumerateFiles(output, "*.cs", SearchOption.AllDirectories));
            Assert.Equal(Path.Combine(output, "Assets", "Beacon.cs"), copy);
            Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(copy));
            Assert.Contains($"guid: {scriptGuid}\n", File.ReadAllText(copy + ".meta"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ResolveBuiltInUpmScriptGuidsFromManifestWithoutPackageCache()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const string uguiImageGuid = "fe87c0e1cc204ed48ad3b37840f39efc";
            const string tmpTextGuid = "f4688fdb7df04437aeb418b961361dc5";
            const string unknownGuid = "deadbeefdeadbeefdeadbeefdeadbeef";
            string assets = Directory.CreateDirectory(Path.Combine(root, "Assets")).FullName;
            string prefab = $$"""
                %YAML 1.1
                --- !u!114 &1
                MonoBehaviour:
                  m_Script: {fileID: 11500000, guid: {{uguiImageGuid}}, type: 3}
                --- !u!114 &2
                MonoBehaviour:
                  m_Script: {fileID: 11500000, guid: {{tmpTextGuid}}, type: 3}
                --- !u!114 &3
                MonoBehaviour:
                  m_Script: {fileID: 11500000, guid: {{unknownGuid}}, type: 3}
                """;
            File.WriteAllText(Path.Combine(assets, "Panel.prefab"), prefab);

            var withoutManifest = ScriptIndex.Load(root, AssetPaths.ProjectFiles(root), null, null, null);
            Assert.Equal(new[] { unknownGuid, tmpTextGuid, uguiImageGuid }.Order(StringComparer.Ordinal),
                withoutManifest.Missing(prefab).Order(StringComparer.Ordinal));

            string packages = Directory.CreateDirectory(Path.Combine(root, "Packages")).FullName;
            File.WriteAllText(Path.Combine(packages, "manifest.json"), """
                {
                  "dependencies": {
                    "com.unity.ugui": "1.0.0",
                    "com.unity.textmeshpro": "3.0.6"
                  }
                }
                """);

            var withManifest = ScriptIndex.Load(root, AssetPaths.ProjectFiles(root), null, null, null);
            Assert.Equal([unknownGuid], withManifest.Missing(prefab));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ResolveScriptGuidsFromExternalPackageCacheOption()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const string externalGuid = "abcdef0123456789abcdef0123456789";
            string project = Path.Combine(root, "project");
            string assets = Directory.CreateDirectory(Path.Combine(project, "Assets")).FullName;
            File.WriteAllText(Path.Combine(assets, "Scene.prefab"), $$"""
                %YAML 1.1
                --- !u!114 &1
                MonoBehaviour:
                  m_Script: {fileID: 11500000, guid: {{externalGuid}}, type: 3}
                """);

            string cache = Directory.CreateDirectory(Path.Combine(root, "ext-cache", "com.example.pkg@1.0.0", "Runtime")).FullName;
            File.WriteAllText(Path.Combine(cache, "Widget.cs"), "public class Widget {}\n");
            File.WriteAllText(Path.Combine(cache, "Widget.cs.meta"), $"fileFormatVersion: 2\nguid: {externalGuid}\n");

            Assert.Equal(2, Program.Main(["audit-assets", "--project", project]));
            Assert.Equal(0, Program.Main(["audit-assets", "--project", project, "--package-cache", Path.Combine(root, "ext-cache")]));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void FilterExternalPackageCacheByManifestVersionAndRequireCompanionDll()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const string staleGuid = "11111111111111111111111111111111";
            const string activeGuid = "22222222222222222222222222222222";
            const string orphanDllGuid = "33333333333333333333333333333333";
            string project = Path.Combine(root, "project");
            string assets = Directory.CreateDirectory(Path.Combine(project, "Assets")).FullName;
            string packages = Directory.CreateDirectory(Path.Combine(project, "Packages")).FullName;
            File.WriteAllText(Path.Combine(packages, "manifest.json"), """
                { "dependencies": { "com.example.pkg": "2.0.0" } }
                """);
            string prefab = $$"""
                %YAML 1.1
                --- !u!114 &1
                MonoBehaviour:
                  m_Script: {fileID: 11500000, guid: {{staleGuid}}, type: 3}
                --- !u!114 &2
                MonoBehaviour:
                  m_Script: {fileID: 11500000, guid: {{activeGuid}}, type: 3}
                --- !u!114 &3
                MonoBehaviour:
                  m_Script: {fileID: 42, guid: {{orphanDllGuid}}, type: 3}
                """;
            File.WriteAllText(Path.Combine(assets, "Scene.prefab"), prefab);

            string cacheRoot = Path.Combine(root, "ext-cache");
            string staleDir = Directory.CreateDirectory(Path.Combine(cacheRoot, "com.example.pkg@1.0.0", "Runtime")).FullName;
            File.WriteAllText(Path.Combine(staleDir, "Old.cs"), "public class Old {}\n");
            File.WriteAllText(Path.Combine(staleDir, "Old.cs.meta"), $"guid: {staleGuid}\n");
            string activeDir = Directory.CreateDirectory(Path.Combine(cacheRoot, "com.example.pkg@2.0.0", "Runtime")).FullName;
            File.WriteAllText(Path.Combine(activeDir, "New.cs"), "public class New {}\n");
            File.WriteAllText(Path.Combine(activeDir, "New.cs.meta"), $"guid: {activeGuid}\n");
            File.WriteAllText(Path.Combine(activeDir, "Orphan.dll.meta"), $"guid: {orphanDllGuid}\n");

            var index = ScriptIndex.Load(project, AssetPaths.ProjectFiles(project), null, null, null, packageCache: cacheRoot);
            Assert.Equal([staleGuid, orphanDllGuid], index.Missing(prefab).Order(StringComparer.Ordinal).ToArray());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ParseBomManifestRejectNullDependencyAndFallbackFromCorruptLock()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const string uguiImageGuid = "fe87c0e1cc204ed48ad3b37840f39efc";
            const string tmpTextGuid = "f4688fdb7df04437aeb418b961361dc5";
            Directory.CreateDirectory(Path.Combine(root, "Assets"));
            string packages = Directory.CreateDirectory(Path.Combine(root, "Packages")).FullName;
            File.WriteAllText(Path.Combine(packages, "packages-lock.json"), "{ invalid json");
            File.WriteAllText(Path.Combine(packages, "manifest.json"), """
                {
                  "dependencies": {
                    "com.unity.ugui": "1.0.0",
                    "com.unity.textmeshpro": null
                  }
                }
                """, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            string prefab = $$"""
                %YAML 1.1
                --- !u!114 &1
                MonoBehaviour:
                  m_Script: {fileID: 11500000, guid: {{uguiImageGuid}}, type: 3}
                --- !u!114 &2
                MonoBehaviour:
                  m_Script: {fileID: 11500000, guid: {{tmpTextGuid}}, type: 3}
                """;
            var index = ScriptIndex.Load(root, AssetPaths.ProjectFiles(root), null, null, null);
            Assert.Equal([tmpTextGuid], index.Missing(prefab));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ReadPackageJsonForHashNamedCacheDirsAndDirectPackageRoot()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const string wrongVerGuid = "44444444444444444444444444444444";
            const string directGuid = "55555555555555555555555555555555";
            const string noPkgJsonGuid = "66666666666666666666666666666666";
            const string gitPkgGuid = "77777777777777777777777777777777";
            string project = Path.Combine(root, "project");
            string assets = Directory.CreateDirectory(Path.Combine(project, "Assets")).FullName;
            string packages = Directory.CreateDirectory(Path.Combine(project, "Packages")).FullName;
            File.WriteAllText(Path.Combine(packages, "packages-lock.json"), """
                {
                  "dependencies": {
                    "com.example.pkg": { "version": "2.0.0", "source": "registry" },
                    "com.example.nopkg": { "version": "2.0.0", "source": "registry" },
                    "com.example.gitpkg": { "version": "https://example.invalid/gitpkg.git", "source": "git", "hash": "1234567890abcdef1234567890abcdef12345678" }
                  }
                }
                """);
            string prefab = $$"""
                %YAML 1.1
                --- !u!114 &1
                MonoBehaviour:
                  m_Script: {fileID: 11500000, guid: {{wrongVerGuid}}, type: 3}
                --- !u!114 &2
                MonoBehaviour:
                  m_Script: {fileID: 11500000, guid: {{directGuid}}, type: 3}
                --- !u!114 &3
                MonoBehaviour:
                  m_Script: {fileID: 11500000, guid: {{noPkgJsonGuid}}, type: 3}
                --- !u!114 &4
                MonoBehaviour:
                  m_Script: {fileID: 11500000, guid: {{gitPkgGuid}}, type: 3}
                """;
            File.WriteAllText(Path.Combine(assets, "Scene.prefab"), prefab);

            // (a) Hash-named folder with conflicting package.json (1.0.0 vs 2.0.0),
            //     hash-named folder without package.json (no version evidence -> rejected),
            //     and Git dependency matched by locked commit hash prefix (accepted).
            string hashCache = Path.Combine(root, "hash-cache");
            string hashPkg = Directory.CreateDirectory(Path.Combine(hashCache, "com.example.pkg@abcdef1234", "Runtime")).FullName;
            File.WriteAllText(Path.Combine(hashCache, "com.example.pkg@abcdef1234", "package.json"), """
                { "name": "com.example.pkg", "version": "1.0.0" }
                """);
            File.WriteAllText(Path.Combine(hashPkg, "Old.cs"), "public class Old {}\n");
            File.WriteAllText(Path.Combine(hashPkg, "Old.cs.meta"), $"guid: {wrongVerGuid}\n");

            string noPkgDir = Directory.CreateDirectory(Path.Combine(hashCache, "com.example.nopkg@deadbeef12", "Runtime")).FullName;
            File.WriteAllText(Path.Combine(noPkgDir, "NoMeta.cs"), "public class NoMeta {}\n");
            File.WriteAllText(Path.Combine(noPkgDir, "NoMeta.cs.meta"), $"guid: {noPkgJsonGuid}\n");

            string gitDir = Directory.CreateDirectory(Path.Combine(hashCache, "com.example.gitpkg@1234567890", "Runtime")).FullName;
            File.WriteAllText(Path.Combine(hashCache, "com.example.gitpkg@1234567890", "package.json"), """
                { "name": "com.example.gitpkg", "version": "0.1.0" }
                """);
            File.WriteAllText(Path.Combine(gitDir, "GitWidget.cs"), "public class GitWidget {}\n");
            File.WriteAllText(Path.Combine(gitDir, "GitWidget.cs.meta"), $"guid: {gitPkgGuid}\n");

            var rejected = ScriptIndex.Load(project, AssetPaths.ProjectFiles(project), null, null, null, packageCache: hashCache);
            var missingFromHashCache = rejected.Missing(prefab).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal([wrongVerGuid, directGuid, noPkgJsonGuid], missingFromHashCache);

            // (b) Direct package root passed to --package-cache with matching name and version
            string directRoot = Path.Combine(root, "direct-pkg");
            string directRuntime = Directory.CreateDirectory(Path.Combine(directRoot, "Runtime")).FullName;
            File.WriteAllText(Path.Combine(directRoot, "package.json"), """
                { "name": "com.example.pkg", "version": "2.0.0" }
                """);
            File.WriteAllText(Path.Combine(directRuntime, "Widget.cs"), "public class Widget {}\n");
            File.WriteAllText(Path.Combine(directRuntime, "Widget.cs.meta"), $"guid: {directGuid}\n");

            var accepted = ScriptIndex.Load(project, AssetPaths.ProjectFiles(project), null, null, null, packageCache: directRoot);
            Assert.DoesNotContain(directGuid, accepted.Missing(prefab));
            Assert.Contains(wrongVerGuid, accepted.Missing(prefab));

            // (c) Manifest-only Git URL pinned to a commit SHA rejects a cache folder with a different revision
            string pinnedProject = Path.Combine(root, "pinned-project");
            Directory.CreateDirectory(Path.Combine(pinnedProject, "Assets"));
            string pinnedPackages = Directory.CreateDirectory(Path.Combine(pinnedProject, "Packages")).FullName;
            File.WriteAllText(Path.Combine(pinnedPackages, "manifest.json"), """
                {
                  "dependencies": {
                    "com.example.gitpkg": "https://example.invalid/gitpkg.git#abcdef1234567890abcdef1234567890abcdef12"
                  }
                }
                """);
            var pinnedRejected = ScriptIndex.Load(pinnedProject, AssetPaths.ProjectFiles(pinnedProject), null, null, null, packageCache: hashCache);
            Assert.Contains(gitPkgGuid, pinnedRejected.Missing(prefab));
        }
        finally { Directory.Delete(root, true); }
    }
}
