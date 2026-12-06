using System.Collections.Concurrent;
using Cpp2Cs.Assets;
using Xunit;

namespace Cpp2Cs.Tests;

public class ShaderAuditTests
{
    [Fact]
    public void ReportOnlyAssignedShaderPropertiesDummyCountsAndEmptyTiles()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            const string guid = "0123456789abcdef0123456789abcdef";
            const string dummy = "1123456789abcdef0123456789abcdef";
            static string Material(string id) => $"Material:\n  m_Shader: {{fileID: 4800000, guid: {id}}}\n  m_SavedProperties:\n    m_Floats:\n    - _Present: 1\n    - first:\n        name: _Absent\n      second: 3\n";
            var inputs = new Dictionary<string, string>
            {
                ["Tint.shader"] = """
                    /* Shader "Wrong" { Properties { _Absent("", Float) = 0 } } */
                    Shader "Synthetic/Tint" { Properties { _Present ("DummyShader } //", Float) = 1 /* } */ } }
                    """,
                ["Tint.shader.meta"] = $"guid: {guid}\n",
                ["Blank.shader"] = "Shader \"Synthetic/Blank\" { //DummyShader\n }",
                ["Blank.shader.meta"] = $"guid: {dummy}\n",
                ["Unused.shader"] = "/* DummyShaderTextExporter */\nShader \"Synthetic/Unused\" {}",
                ["Swatch.mat"] = Material(guid), ["Placeholder.mat"] = Material(dummy),
                ["Second.mat"] = Material(dummy), ["Unknown.mat"] = Material(new string('0', 32)),
                ["Null.asset"] = $"MonoBehaviour:\n  m_Script: {{fileID: 13312}}\n  m_Sprite: {{fileID: 0, guid: {guid}, type: 3}}\n",
                ["Tiles.asset"] = "--- !u!114 &1\nMonoBehaviour:\n  m_Script: {fileID: 13312, type: 0}\n--- !u!114 &2\nMonoBehaviour:\n  m_Script: {fileID: 13312, type: 0}\n  m_Sprite: {fileID: 2}\n"
            };
            foreach (var (name, data) in inputs) File.WriteAllText(Path.Combine(root.FullName, name), data);
            var hits = new ConcurrentBag<(string, string, string)>();
            ShaderAudit.Check(Directory.GetFiles(root.FullName), (path, code, detail) => hits.Add((path, code, detail)));
            Assert.Equal(5, hits.Count);
            Assert.Contains(hits, h => h.Item1 == Path.Combine(root.FullName, "Null.asset") && h.Item2 == "TILE_EMPTY_SPRITE");
            Assert.Contains((Path.Combine(root.FullName, "Blank.shader"), "DUMMY_SHADER_PRESENT", "Dummy shader Synthetic/Blank. Referencing materials: 2."), hits);
            Assert.Contains((Path.Combine(root.FullName, "Unused.shader"), "DUMMY_SHADER_PRESENT", "Dummy shader Synthetic/Unused. Referencing materials: 0."), hits);
            Assert.Contains((Path.Combine(root.FullName, "Swatch.mat"), "MATERIAL_SHADER_PROP_MISSING", "Shader Synthetic/Tint does not declare _Absent."), hits);
            Assert.Contains(hits, h => h.Item1 == Path.Combine(root.FullName, "Tiles.asset") && h.Item2 == "TILE_EMPTY_SPRITE");
        }
        finally { root.Delete(true); }
    }
}
