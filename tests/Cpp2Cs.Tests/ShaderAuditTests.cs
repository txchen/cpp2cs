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

    [Fact]
    public void IgnoreStaleMaterialPropertiesUnusedByActiveShaderBody()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            const string guid = "22222222222222222222222222222222";
            File.WriteAllText(Path.Combine(root.FullName, "UnlitTint.shader"), """
                Shader "Synthetic/UnlitTint" {
                    Properties {
                        _MainTex ("Texture", 2D) = "white" {}
                    }
                    SubShader {
                        Tags { "Note" = "[_QuotedNotState]" }
                        Pass {
                            Blend [_SrcBlend] OneMinusSrcAlpha
                            CGPROGRAM
                            #pragma vertex vert
                            #pragma fragment frag
                            sampler2D _MainTex;
                            fixed4 _UndeclaredTint;
                            fixed4 frag(float2 uv : TEXCOORD0) : SV_Target {
                                return tex2D(_MainTex, uv) * _UndeclaredTint;
                            }
                            ENDCG
                        }
                    }
                }
                """);
            File.WriteAllText(Path.Combine(root.FullName, "UnlitTint.shader.meta"), $"guid: {guid}\n");
            File.WriteAllText(Path.Combine(root.FullName, "Card.mat"), $$"""
                %YAML 1.1
                --- !u!21 &2100000
                Material:
                  m_Shader: {fileID: 4800000, guid: {{guid}}, type: 3}
                  m_SavedProperties:
                    m_Floats:
                    - _BumpScale: 1
                    - _Cutoff: 0.5
                    - _Glossiness: 0.5
                    - _Metallic: 0
                    - _Mode: 0
                    - _OcclusionStrength: 1
                    - _Parallax: 0.02
                    - _QuotedNotState: 1
                    - _SrcBlend: 5
                    - _ZWrite: 1
                    m_Colors:
                    - _UndeclaredTint: {r: 1, g: 1, b: 1, a: 1}
                    m_TexEnvs:
                    - _MainTex:
                        m_Texture: {fileID: 0}
                """);

            var hits = new ConcurrentBag<(string Path, string Code, string Detail)>();
            ShaderAudit.Check(Directory.GetFiles(root.FullName), (path, code, detail) => hits.Add((path, code, detail)));
            var finding = Assert.Single(hits, h => h.Code == "MATERIAL_SHADER_PROP_MISSING");
            Assert.Equal("Shader Synthetic/UnlitTint does not declare _SrcBlend, _UndeclaredTint.", finding.Detail);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void KeepMissingPropertiesWhenShaderHasUsePassOrUnresolvedInclude()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            const string includeGuid = "33333333333333333333333333333333";
            const string usePassGuid = "44444444444444444444444444444444";
            File.WriteAllText(Path.Combine(root.FullName, "WithInclude.shader"), """
                Shader "Synthetic/WithInclude" {
                    Properties { _MainTex ("Tex", 2D) = "white" {} }
                    SubShader { Pass {
                        CGPROGRAM
                        #include "MissingShared.cginc"
                        fixed4 frag() : SV_Target { return 1; }
                        ENDCG
                    } }
                }
                """);
            File.WriteAllText(Path.Combine(root.FullName, "WithInclude.shader.meta"), $"guid: {includeGuid}\n");
            File.WriteAllText(Path.Combine(root.FullName, "WithUsePass.shader"), """
                Shader "Synthetic/WithUsePass" {
                    Properties { _MainTex ("Tex", 2D) = "white" {} }
                    SubShader {
                        UsePass "External/Shared/BASE"
                    }
                }
                """);
            File.WriteAllText(Path.Combine(root.FullName, "WithUsePass.shader.meta"), $"guid: {usePassGuid}\n");
            static string Mat(string guid) => $$"""
                %YAML 1.1
                --- !u!21 &2100000
                Material:
                  m_Shader: {fileID: 4800000, guid: {{guid}}, type: 3}
                  m_SavedProperties:
                    m_Floats:
                    - _HiddenProp: 1
                """;
            File.WriteAllText(Path.Combine(root.FullName, "Inc.mat"), Mat(includeGuid));
            File.WriteAllText(Path.Combine(root.FullName, "Use.mat"), Mat(usePassGuid));

            var hits = new ConcurrentBag<(string Path, string Code, string Detail)>();
            ShaderAudit.Check(Directory.GetFiles(root.FullName), (path, code, detail) => hits.Add((path, code, detail)));
            Assert.Contains((Path.Combine(root.FullName, "Inc.mat"), "MATERIAL_SHADER_PROP_MISSING", "Shader Synthetic/WithInclude does not declare _HiddenProp."), hits);
            Assert.Contains((Path.Combine(root.FullName, "Use.mat"), "MATERIAL_SHADER_PROP_MISSING", "Shader Synthetic/WithUsePass does not declare _HiddenProp."), hits);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void ResolveSpecificNamedPassForUsePass()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            const string libGuid = "55555555555555555555555555555555";
            const string consumerGuid = "66666666666666666666666666666666";
            File.WriteAllText(Path.Combine(root.FullName, "Library.shader"), """
                Shader "Synthetic/Library" {
                    Properties { _MainTex ("Tex", 2D) = "white" {} }
                    SubShader {
                        Pass {
                            Name "One"
                            CGPROGRAM
                            fixed4 _FromOne;
                            fixed4 frag() : SV_Target { return _FromOne; }
                            ENDCG
                        }
                        Pass {
                            Name "Two"
                            CGPROGRAM
                            fixed4 _FromTwo;
                            fixed4 frag() : SV_Target { return _FromTwo; }
                            ENDCG
                        }
                    }
                    SubShader {
                        CGINCLUDE
                        fixed4 _FromSiblingSubShader;
                        ENDCG
                        Pass {
                            CGPROGRAM
                            fixed4 frag() : SV_Target { return _FromSiblingSubShader; }
                            ENDCG
                        }
                    }
                }
                """);
            File.WriteAllText(Path.Combine(root.FullName, "Library.shader.meta"), $"guid: {libGuid}\n");
            File.WriteAllText(Path.Combine(root.FullName, "Consumer.shader"), """
                Shader "Synthetic/Consumer" {
                    Properties { _MainTex ("Tex", 2D) = "white" {} }
                    SubShader {
                        UsePass "Synthetic/Library/ONE"
                    }
                }
                """);
            File.WriteAllText(Path.Combine(root.FullName, "Consumer.shader.meta"), $"guid: {consumerGuid}\n");
            File.WriteAllText(Path.Combine(root.FullName, "Use.mat"), $$"""
                %YAML 1.1
                --- !u!21 &2100000
                Material:
                  m_Shader: {fileID: 4800000, guid: {{consumerGuid}}, type: 3}
                  m_SavedProperties:
                    m_Colors:
                    - _FromOne: {r: 1, g: 1, b: 1, a: 1}
                    - _FromTwo: {r: 1, g: 1, b: 1, a: 1}
                    - _FromSiblingSubShader: {r: 1, g: 1, b: 1, a: 1}
                    - _Unused: {r: 1, g: 1, b: 1, a: 1}
                """);

            var hits = new ConcurrentBag<(string Path, string Code, string Detail)>();
            ShaderAudit.Check(Directory.GetFiles(root.FullName), (path, code, detail) => hits.Add((path, code, detail)));
            var finding = Assert.Single(hits, h => h.Code == "MATERIAL_SHADER_PROP_MISSING");
            Assert.Equal("Shader Synthetic/Consumer does not declare _FromOne.", finding.Detail);
        }
        finally { root.Delete(true); }
    }
}
