using System.Text;
using System.Text.Json;
using Xunit;

namespace Cpp2Cs.Tests;

public sealed class WaveThreeTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    string Project => Path.Combine(root, "project");
    string Out => Path.Combine(root, "out");
    string Report => Path.Combine(root, "report.json");

    void WriteText(string baseDir, string relative, string text)
    {
        string path = Path.Combine(baseDir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }

    [Fact]
    public void PreviewTimelineAndShaderRepairsWithoutChangingTheExport()
    {
        const string shader = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string compute = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string script = "cccccccccccccccccccccccccccccccc";
        const string library = "dddddddddddddddddddddddddddddddd";
        WriteText(Project, "Assets/Tint.shader", "Shader \"Sample/Tint\" {}");
        WriteText(Project, "Assets/Tint.shader.meta", $"guid: {shader}\n");
        WriteText(Project, "Assets/Blend.compute", "#pragma kernel Blend\n");
        WriteText(Project, "Assets/Blend.compute.meta", $"guid: {compute}\n");
        const string duplicate = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
        WriteText(Project, "Assets/Shared.shader", "Shader \"Sample/Shared\" {}");
        WriteText(Project, "Assets/Shared.shader.meta", $"guid: {duplicate}\n");
        WriteText(Project, "Assets/Shared.asset", "%YAML 1.1\n");
        WriteText(Project, "Assets/Shared.asset.meta", $"guid: {duplicate}\n");
        WriteText(Project, "Assets/Tracks.dll.meta", $"guid: {library}\n");
        WriteText(Project, "Assets/Clip.cs", "public class Clip {}");
        WriteText(Project, "Assets/Clip.cs.meta", $"guid: {script}\n");
        string map = Path.Combine(root, "map.json");
        Reports.Save(map, new ScriptIdentityMap(1, [new("Tracks.dll", "", "Clip", script, 11500000)]));
        int id = Assets.ScriptFileId.For("", "Clip");
        WriteText(Project, "Assets/Clip.playable", $"m_Script: {{fileID: {id}, guid: {library}, type: 3}}\n");
        string material = $"m_Shader: {{fileID: 4800000, guid: {shader}, type: 2}}\r\n";
        string effect = $"kernel: {{guid: {compute}, type: 2, fileID: 7200000}}\n";
        string unchanged = $$"""
            ambiguous: {fileID: 4800000, guid: {{duplicate}}, type: 2}
            wrongKind: {fileID: 4800000, guid: {{compute}}, type: 2}
            missing: {fileID: 7200000, guid: {{script}}, type: 2}
            note: "{fileID: 4800000, guid: {{shader}}, type: 2}"
            """;
        WriteText(Project, "Assets/Tint.mat", material);
        WriteText(Project, "Assets/Blend.vfx", effect + unchanged);

        string preview = Path.Combine(root, "preview.json");
        string[] args = ["repair-assets", "--raw", Project, "--identity-map", map];
        Assert.Equal(0, Program.Main([.. args, "--dry-run", "--report", preview]));
        Assert.Equal(material, File.ReadAllText(Path.Combine(Project, "Assets/Tint.mat")));
        Assert.Equal(0, Program.Main([.. args, "--out", Out, "--report", Report]));
        Assert.Equal(File.ReadAllBytes(preview), File.ReadAllBytes(Report));
        Assert.Equal(["SCRIPT_REMAP", "SHADER_REFERENCE_TYPE", "SHADER_REFERENCE_TYPE"],
            Reports.Load<Assets.AssetReport>(Report).Items.Select(i => i.Code));
        string Read(string name) => File.ReadAllText(Path.Combine(Out, "Assets", name));
        Assert.Equal($"m_Script: {{fileID: 11500000, guid: {script}, type: 3}}\n", Read("Clip.playable"));
        Assert.Equal(material.Replace("type: 2", "type: 3"), Read("Tint.mat"));
        Assert.Equal(effect.Replace("type: 2", "type: 3") + unchanged, Read("Blend.vfx"));
    }

    [Fact]
    public void InspectCouplingComputesDirectMethodsAndReverseCallerClosure()
    {
        // Build 3-method sample: Caller (0) -> SdkLeaf (1, returns System.Double), Unrelated (2)
        // Coupling prefix "System.Double" directly matches SdkLeaf (return type) and Caller reaches it at distance 1 via reverse BFS!
        var sample = new BinarySample();
        int callerName = sample.Name("Caller");
        int leafName = sample.Name("SdkLeaf");
        int otherName = sample.Name("Other");

        // Replace type 0 with System.Void at types[0] is NOT needed; keep types[0]=System.Double for SdkLeaf,
        // and add a Void descriptor at types[3] for Caller and Other!
        int voidDescOff = 2000;
        BinarySample.Put(sample.Image, 1024 + voidDescOff + 8, 1 << 16); // ELEMENT_TYPE_VOID
        int typesArrOff = 1600;
        sample.Image.AsSpan(1024 + 336, 24).CopyTo(sample.Image.AsSpan(1024 + typesArrOff));
        sample.Pointer(typesArrOff + 24, voidDescOff);
        sample.Word(128 + 48, 4);
        sample.Pointer(128 + 56, typesArrOff);

        var m0 = sample.Tables[5].GetRange(0, 32).ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(m0.AsSpan(0), callerName);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(m0.AsSpan(8), 3); // void
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(m0.AsSpan(20), 0x06000001);
        var m1 = sample.Tables[5].GetRange(0, 32).ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(m1.AsSpan(0), leafName);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(m1.AsSpan(8), 0); // System.Double
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(m1.AsSpan(20), 0x06000002);
        var m2 = (byte[])m0.Clone();
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(m2.AsSpan(0), otherName);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(m2.AsSpan(20), 0x06000003);
        sample.Tables[5].Clear();
        sample.Tables[5].AddRange([.. m0, .. m1, .. m2]);
        sample.Tables[19][64] = 3;

        new byte[] { 0xe8, 0x1b, 0x00, 0x00, 0x00, 0xc3 }.CopyTo(sample.Image, 512);
        sample.Image[512 + 0x20] = 0xc3;
        sample.Image[512 + 0x40] = 0xc3;

        int ptrTableOff = 2100;
        sample.Word(ptrTableOff, BinarySample.Base + 0x1000);
        sample.Word(ptrTableOff + 8, BinarySample.Base + 0x1020);
        sample.Word(ptrTableOff + 16, BinarySample.Base + 0x1040);
        sample.Word(48, 3);
        sample.Pointer(56, ptrTableOff);

        sample.Files((pePath, metaPath) =>
        {
            using var peFile = new MappedFile(pePath);
            using var metaFile = new MappedFile(metaPath);
            var pe = BinaryImages.Open(peFile);
            var metadata = new Metadata(metaFile);
            var reg = Registrations.Find(pe, metadata);
            var types = new RuntimeTypes(pe, metadata, reg);

            var result = CouplingQuery.Compute(pe, metadata, reg, types, [], ["System.Double"]);
            Assert.Contains("Sample.dll", result.Assemblies);
            Assert.Equal(["Sample.dll!0x06000002"], result.DirectMethods);
            Assert.Equal(2, result.Closure.Length);
            Assert.Equal((0, "Sample.dll!0x06000002"), (result.Closure[0].Distance, result.Closure[0].MethodKey));
            Assert.Equal((1, "Sample.dll!0x06000001"), (result.Closure[1].Distance, result.Closure[1].MethodKey));
            Assert.DoesNotContain(result.Closure, e => e.MethodKey == "Sample.dll!0x06000003");

            // CLI smoke + empty prefix rejection
            Assert.Equal(0, Program.Main(["inspect", "--binary", pePath, "--metadata", metaPath, "--coupling", "System.Double"]));
            Assert.Equal(1, Program.Main(["inspect", "--binary", pePath, "--metadata", metaPath, "--coupling", "   "]));
            return 0;
        });
    }

    [Fact]
    public void RepairAssetsAppliesConfigDrivenGuidRemapAndRejectsMalformedSpecs()
    {
        const string oldGuidA = "11111111111111111111111111111111";
        const string newGuidA = "22222222222222222222222222222222";
        const string oldGuidB = "33333333333333333333333333333333";
        const string newGuidB = "44444444444444444444444444444444";

        WriteText(Project, "Assets/Scene.unity", $$"""
            %YAML 1.1
            --- !u!114 &1
            MonoBehaviour:
              m_Script: {fileID: 11500000, guid: {{oldGuidA}}, type: 3}
              m_Reordered: {guid: {{oldGuidA}}, type: 3, fileID: 11500000}
              m_Quoted: "{fileID: 11500000, guid: {{oldGuidA}}, type: 3}"
              m_Multiline: "line1
                {fileID: 11500000, guid: {{oldGuidA}}, type: 3}"
              m_Block: |-
                {fileID: 11500000, guid: {{oldGuidA}}, type: 3}
              m_Apostrophe: Cuts 'n More
              m_AfterApostrophe: {fileID: 11500000, guid: {{oldGuidA}}, type: 3}
              m_SeqBlock:
              - |
                {fileID: 11500000, guid: {{oldGuidA}}, type: 3}
              - {fileID: 11500000, guid: {{oldGuidA}}, type: 3}
              m_List:
              - label: |
                  {fileID: 11500000, guid: {{oldGuidA}}, type: 3}
                ref: {fileID: 11500000, guid: {{oldGuidA}}, type: 3}
              m_Commented: 1 # {fileID: 11500000, guid: {{oldGuidA}}, type: 3}
              m_Other: {fileID: 42, guid: {{oldGuidB}}, type: 3}
              m_Unmatched: {fileID: 99, guid: {{oldGuidB}}, type: 3}
            """);
        WriteText(Project, "Assets/Tint.mat", $$"""
            Material:
              m_Shader: {fileID: 4800000, guid: {{oldGuidA}}, type: 3}
            """);

        string remapPath = Path.Combine(root, "remap.json");
        File.WriteAllText(remapPath, $$"""
            {
              "schemaVersion": 1,
              "remaps": [
                { "fromGuid": "{{oldGuidA}}", "fromFileId": null, "toGuid": "{{newGuidA}}", "toFileId": null },
                { "fromGuid": "{{oldGuidB}}", "fromFileId": 42, "toGuid": "{{newGuidB}}", "toFileId": 77 }
              ]
            }
            """);

        Assert.Equal(0, Program.Main(["repair-assets", "--raw", Project, "--out", Out, "--guid-remap", remapPath, "--report", Report]));
        string scene = File.ReadAllText(Path.Combine(Out, "Assets/Scene.unity"));
        Assert.Contains($"{{fileID: 11500000, guid: {newGuidA}, type: 3}}", scene);
        Assert.Contains($"{{guid: {newGuidA}, type: 3, fileID: 11500000}}", scene); // reordered keys rewritten
        Assert.Contains($"m_Quoted: \"{{fileID: 11500000, guid: {oldGuidA}, type: 3}}\"", scene); // quoted string untouched
        Assert.Contains($"m_Multiline: \"line1\n    {{fileID: 11500000, guid: {oldGuidA}, type: 3}}\"", scene); // multiline quoted untouched
        Assert.Contains($"m_Block: |-\n    {{fileID: 11500000, guid: {oldGuidA}, type: 3}}", scene); // block scalar untouched
        Assert.Contains($"m_AfterApostrophe: {{fileID: 11500000, guid: {newGuidA}, type: 3}}", scene); // 'n in plain scalar did not open quote
        Assert.Contains($"m_SeqBlock:\n  - |\n    {{fileID: 11500000, guid: {oldGuidA}, type: 3}}\n  - {{fileID: 11500000, guid: {newGuidA}, type: 3}}", scene); // - | block untouched, next item remapped
        Assert.Contains($"- label: |\n      {{fileID: 11500000, guid: {oldGuidA}, type: 3}}\n    ref: {{fileID: 11500000, guid: {newGuidA}, type: 3}}", scene); // sibling after sequence block scalar remapped
        Assert.Contains($"# {{fileID: 11500000, guid: {oldGuidA}, type: 3}}", scene); // comment untouched
        Assert.Contains($"{{fileID: 77, guid: {newGuidB}, type: 3}}", scene);
        Assert.Contains($"{{fileID: 99, guid: {oldGuidB}, type: 3}}", scene);
        Assert.Contains($"{{fileID: 4800000, guid: {newGuidA}, type: 3}}", File.ReadAllText(Path.Combine(Out, "Assets/Tint.mat")));

        using var doc = JsonDocument.Parse(File.ReadAllBytes(Report));
        var codes = doc.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("code").GetString()!).ToArray();
        Assert.Equal(["GUID_REMAP", "GUID_REMAP"], codes);

        // Direct unit tests for the 3 YAML 1.2 node-boundary probes:
        var remap = Assets.GuidRemap.Load(remapPath);

        string multilinePlain = $"label: Rock\n  'n Roll\nref: {{fileID: 42, guid: {oldGuidB}, type: 3}}\n";
        string afterPlain = remap.Apply(multilinePlain, out int plainCount);
        Assert.Equal(1, plainCount);
        Assert.Contains($"ref: {{fileID: 77, guid: {newGuidB}, type: 3}}", afterPlain);

        string nestedSeqBlock = $"- - |\n    fake {{fileID: 42, guid: {oldGuidB}, type: 3}}\n  - {{fileID: 42, guid: {oldGuidB}, type: 3}}\n";
        string afterNested = remap.Apply(nestedSeqBlock, out int nestedCount);
        Assert.Equal(1, nestedCount);
        Assert.Contains($"fake {{fileID: 42, guid: {oldGuidB}, type: 3}}", afterNested);
        Assert.Contains($"  - {{fileID: 77, guid: {newGuidB}, type: 3}}", afterNested);

        string anchored = $"label: &a \"{{fileID: 42, guid: {oldGuidB}, type: 3}}\"\nother: !tag \"{{fileID: 42, guid: {oldGuidB}, type: 3}}\"\n";
        string afterAnchored = remap.Apply(anchored, out int anchoredCount);
        Assert.Equal(0, anchoredCount);
        Assert.Equal(anchored, afterAnchored);

        // Plain scalar containing '{...}' must stay untouched; real ref below is remapped
        string plainWithBraces = $"label: Example {{fileID:42,guid:{oldGuidB},type:3}}\nref: {{fileID: 42, guid: {oldGuidB}, type: 3}}\n";
        string afterPlainBraces = remap.Apply(plainWithBraces, out int plainBraceCount);
        Assert.Equal(1, plainBraceCount);
        Assert.StartsWith($"label: Example {{fileID:42,guid:{oldGuidB},type:3}}\n", afterPlainBraces);
        Assert.Contains($"ref: {{fileID: 77, guid: {newGuidB}, type: 3}}", afterPlainBraces);

        // Multiline plain scalar across a blank line
        string plainBlankLine = $"label: Rock\n\n  'n Roll\nref: {{fileID: 42, guid: {oldGuidB}, type: 3}}\n";
        string afterPlainBlank = remap.Apply(plainBlankLine, out int plainBlankCount);
        Assert.Equal(1, plainBlankCount);
        Assert.Contains($"ref: {{fileID: 77, guid: {newGuidB}, type: 3}}", afterPlainBlank);

        // Multiline flow-mapping reference
        string multilineFlow = $"ref: {{fileID: 42,\n  guid: {oldGuidB},\n  type: 3}}\n";
        string afterMultilineFlow = remap.Apply(multilineFlow, out int multilineFlowCount);
        Assert.Equal(1, multilineFlowCount);
        Assert.Contains($"ref: {{fileID: 77, guid: {newGuidB}, type: 3}}", afterMultilineFlow);

        // Quoted string inside flow mapping containing fake fileID/guid/type must stay untouched
        string quotedFlow = $"{{caption: \"example, fileID: 42, guid: {oldGuidB}, type: 3, status: missing\"}}\n";
        string afterQuotedFlow = remap.Apply(quotedFlow, out int quotedFlowCount);
        Assert.Equal(0, quotedFlowCount);
        Assert.Equal(quotedFlow, afterQuotedFlow);

        // Multiline flow mapping inside a flow sequence followed by a second flow mapping on the same line
        string flowSeq = $"refs: [{{fileID: 42,\n  guid: {oldGuidB}, type: 3}}, {{fileID: 42, guid: {oldGuidB}, type: 3}}]\n";
        string afterFlowSeq = remap.Apply(flowSeq, out int flowSeqCount);
        Assert.Equal(2, flowSeqCount);
        Assert.Equal($"refs: [{{fileID: 77, guid: {newGuidB}, type: 3}}, {{fileID: 77, guid: {newGuidB}, type: 3}}]\n", afterFlowSeq);

        // YAML 1.2.2 §7.4.2: unquoted plain key with no space after ':' is a plain key with null value -> 0 replacements
        string noSpacePlain = $"fields: {{fileID:42,guid:{oldGuidB},type:3}}\n";
        string afterNoSpace = remap.Apply(noSpacePlain, out int noSpaceCount);
        Assert.Equal(0, noSpaceCount);
        Assert.Equal(noSpacePlain, afterNoSpace);

        // Quoted key "guid" is valid and preserves its quoted spelling
        string quotedKey = $"ref: {{fileID: 42, \"guid\": {oldGuidB}, type: 3}}\n";
        string afterQuotedKey = remap.Apply(quotedKey, out int quotedKeyCount);
        Assert.Equal(1, quotedKeyCount);
        Assert.Equal($"ref: {{fileID: 77, \"guid\": {newGuidB}, type: 3}}\n", afterQuotedKey);

        // YAML 1.2.2 §5.7 escapes: "\fileID" is form-feed + "ileID" (0 replacements), "\u0067uid" is "guid" (1 replacement)
        string formFeedKey = $"{{\"\\fileID\": 42, guid: {oldGuidB}, type: 3}}\n";
        string afterFormFeed = remap.Apply(formFeedKey, out int formFeedCount);
        Assert.Equal(0, formFeedCount);
        Assert.Equal(formFeedKey, afterFormFeed);

        string unicodeKey = $"{{fileID: 42, \"\\u0067uid\": {oldGuidB}, type: 3}}\n";
        string afterUnicodeKey = remap.Apply(unicodeKey, out int unicodeKeyCount);
        Assert.Equal(1, unicodeKeyCount);
        Assert.Equal($"{{fileID: 77, \"\\u0067uid\": {newGuidB}, type: 3}}\n", afterUnicodeKey);

        // Whitespace in \u escape and invalid escape \q in another value must reject with 0 replacements
        string spaceHexKey = $"{{fileID: 42, \"\\u 067uid\": {oldGuidB}, type: 3}}\n";
        Assert.Equal(spaceHexKey, remap.Apply(spaceHexKey, out int spaceHexCount));
        Assert.Equal(0, spaceHexCount);

        string invalidValEscape = $"{{label: \"\\q\", fileID: 42, guid: {oldGuidB}, type: 3}}\n";
        Assert.Equal(invalidValEscape, remap.Apply(invalidValEscape, out int invalidValCount));
        Assert.Equal(0, invalidValCount);

        // JSON-style adjacent value after quoted flow key: {"ref":{fileID: 42, guid: ..., type: 3}}
        string adjacentJson = $"{{\"ref\":{{fileID: 42, guid: {oldGuidB}, type: 3}}}}\n";
        string afterAdjacent = remap.Apply(adjacentJson, out int adjacentCount);
        Assert.Equal(1, adjacentCount);
        Assert.Equal($"{{\"ref\":{{fileID: 77, guid: {newGuidB}, type: 3}}}}\n", afterAdjacent);

        // Negative: unknown property, duplicate property, trailing newline in GUID -> exit 1
        string badRemap = Path.Combine(root, "bad-remap.json");
        File.WriteAllText(badRemap, """{"schemaVersion":1,"extra":true,"remaps":[]}""");
        Assert.Equal(1, Program.Main(["repair-assets", "--raw", Project, "--out", Path.Combine(root, "out2"), "--guid-remap", badRemap]));
        File.WriteAllText(badRemap, $$"""{"schemaVersion":1,"schemaVersion":1,"remaps":[{"fromGuid":"{{oldGuidA}}","toGuid":"{{newGuidA}}"}]}""");
        Assert.Equal(1, Program.Main(["repair-assets", "--raw", Project, "--out", Path.Combine(root, "out3"), "--guid-remap", badRemap]));
        File.WriteAllText(badRemap, $$"""{"schemaVersion":1,"remaps":[{"fromGuid":"{{oldGuidA}}\n","toGuid":"{{newGuidA}}"}]}""");
        Assert.Equal(1, Program.Main(["repair-assets", "--raw", Project, "--out", Path.Combine(root, "out4"), "--guid-remap", badRemap]));
    }

    [Fact]
    public void AuditAssetsWritesAndVerifiesDeterministicAssetManifest()
    {
        WriteText(Project, "Assets/Keep.txt", "hello");
        WriteText(Project, "Assets/icon..bak", "dots-in-filename"); // legal filename containing ".."
        WriteText(Project, "Assets/Modify.txt", "before");
        WriteText(Project, "Assets/DeleteMe.txt", "bye");
        string manifest = Path.Combine(root, "manifest.json");

        // Coincident --write-manifest and --report must fail with exit 1
        Assert.Equal(1, Program.Main(["audit-assets", "--project", Project, "--write-manifest", manifest, "--report", manifest]));

        // Write manifest & verify cleanly (exit 0)
        Assert.Equal(0, Program.Main(["audit-assets", "--project", Project, "--write-manifest", manifest]));
        Assert.Equal(0, Program.Main(["audit-assets", "--project", Project, "--verify-manifest", manifest, "--report", Report]));

        // Mutate project: modify one, delete one, add one unexpected
        WriteText(Project, "Assets/Modify.txt", "after");
        File.Delete(Path.Combine(Project, "Assets/DeleteMe.txt"));
        WriteText(Project, "Assets/Extra.txt", "surprise");

        Assert.Equal(2, Program.Main(["audit-assets", "--project", Project, "--verify-manifest", manifest, "--report", Report]));
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Report));
        var codes = doc.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("code").GetString()!).ToArray();
        Assert.Equal(["MANIFEST_FILE_MISSING", "MANIFEST_HASH_MISMATCH", "MANIFEST_UNEXPECTED_FILE"], codes);

        // Negative: both flags together, wrong version, duplicate property, absolute path, trailing newline in hash -> exit 1
        Assert.Equal(1, Program.Main(["audit-assets", "--project", Project, "--write-manifest", manifest, "--verify-manifest", manifest]));
        string badManifest = Path.Combine(root, "bad-manifest.json");
        File.WriteAllText(badManifest, """{"schemaVersion":2,"files":[]}""");
        Assert.Equal(1, Program.Main(["audit-assets", "--project", Project, "--verify-manifest", badManifest]));
        File.WriteAllText(badManifest, """{"schemaVersion":1,"schemaVersion":1,"files":[]}""");
        Assert.Equal(1, Program.Main(["audit-assets", "--project", Project, "--verify-manifest", badManifest]));
        File.WriteAllText(badManifest, """{"schemaVersion":1,"files":[{"path":"/etc/passwd","size":1,"sha256":"0000000000000000000000000000000000000000000000000000000000000000"}]}""");
        Assert.Equal(1, Program.Main(["audit-assets", "--project", Project, "--verify-manifest", badManifest]));
        File.WriteAllText(badManifest, """{"schemaVersion":1,"files":[{"path":"Assets/Keep.txt","size":5,"sha256":"0000000000000000000000000000000000000000000000000000000000000000\n"}]}""");
        Assert.Equal(1, Program.Main(["audit-assets", "--project", Project, "--verify-manifest", badManifest]));
    }

    public void Dispose() => Directory.Delete(root, true);
}
