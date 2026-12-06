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
}
