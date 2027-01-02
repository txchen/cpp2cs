namespace Cpp2Cs;

static class CliHelp
{
    public static int Version()
    {
        Console.WriteLine(SourceHeader.ToolVersion);
        return 0;
    }

    public static int Overview()
    {
        Console.WriteLine(
            "cpp2cs inspect | dummy | scaffold | slice | lift | apply | check-method | verify | ledger | verify-dynamic | provenance | check-reachability | inspect-shaders | lift-shader | verify-shaders | repair-assets | audit-assets\nUse VERB --help for options."
        );
        return 0;
    }

    public static int Usage(string verb)
    {
        if (verb == "provenance")
        {
            Console.WriteLine("cpp2cs provenance --in DIR [--in DIR]... [--out FILE] [--json FILE] [--methods-out FILE] [--fail-on-missing] [--fail-on-hand]\nScan headers, method annotations, modifications, fallbacks and unverified gaps. Print a risk heatmap and optionally write TSV and JSON. Use --fail-on-missing for missing headers or invalid method annotations. Use --fail-on-hand for manual files or methods.");
            return 0;
        }
        if (verb == "check-reachability")
        {
            Console.WriteLine("cpp2cs check-reachability --dll-dir DIR [--project DIR] [--game-assemblies NAME[,NAME]...]... [--binary FILE --metadata FILE] [--roots-file FILE] [--scope-trims FILE] [--zero-nie] [--strict-third-party] [--json FILE] [--tsv FILE]\nTrace unsupported and unimplemented exception sites from all game methods (default Assembly-CSharp). Add --project to include asset-mounted callbacks. Exit 2 for untrimmed reachable stubs. Use --strict-third-party to include defensive throws, stripped package enumerators and all untrimmed third-party stubs.\nList exclusions in --scope-trims JSON. Matched stubs remain visible as scope_trimmed. JSON records input.scopeTrimsSha256.\nAdd --zero-nie for exit 2 on NotImplementedException throws, including trimmed and uncalled methods. It checks all project and third-party assemblies, not just --game-assemblies. It skips assembly names mscorlib, netstandard, System, System.*, Mono.*, UnityEngine, UnityEngine.*, Unity.*, UnityEditor and UnityEditor.*. All DLLs remain in the reachability graph.\nTSV lists reachability items and trimmed rows only. Use JSON for the separate throw lists.");
            return 0;
        }
        if (verb == "verify-shaders")
        {
            Console.WriteLine("cpp2cs verify-shaders --project DIR [--dxbc FILE] [--json FILE] [--tsv FILE] [--check-constants] [--strict] [--require-coverage]\nCheck shader passes and material keywords. Supply inspect-shaders --disasm JSON for DXBC evidence. Add --check-constants to compare distinctive literals. Exit 2 for HIGH findings or any finding with --strict.");
            return 0;
        }
        if (verb == "lift-shader")
        {
            Console.WriteLine("cpp2cs lift-shader --dxbc FILE (--shader GUID-OR-NAME | --all) [--stage vs|ps|cs] [--program INDEX | --all-programs] [--out FILE-OR-DIR] [--json FILE] [--require-coverage]\nLift inspect-shaders --disasm JSON to HLSL. Select one program per stage by default. INDEX is zero-based in programs. Use --out DIR for multiple results. One result defaults to stdout.");
            return 0;
        }
        if (verb == "inspect-shaders")
        {
            Console.WriteLine("cpp2cs inspect-shaders --in PATH [--shader NAME] [--disasm] [--out FILE]\nRead serialized Shader or ComputeShader YAML. Scan .shader, .compute and shader .asset files. Filter by name substring. Use --disasm for DXBC instructions and .json for JSON output.");
            return 0;
        }
        if (verb is "repair-assets" or "audit-assets")
        {
            Console.WriteLine(verb == "repair-assets"
                ? "cpp2cs repair-assets --raw DIR (--out DIR | --dry-run) [--original DIR] [--identity-map FILE] [--code DIR] [--guid-remap FILE] [--restore-compression] [--report FILE]\nUse --restore-compression with --original to restore proven block compression. Preview with --dry-run."
                : "cpp2cs audit-assets --project DIR [--original DIR] [--require-original-coverage] [--built-data DIR] [--package-cache DIR] [--shim-dir DIR]... [--addressables-spec FILE] [--write-manifest FILE | --verify-manifest FILE] [--portability] [--report FILE | --report - | --json]\nUse --report - or --json for read-only JSON on stdout. Add --portability for WebGL and mobile scripts.\nCheck URP Light2D migration and renderer feature bindings, texture expansion and block alignment, Unity object construction, finalizer APIs, localization GUIDs, WAV sample loops and shader textures (--original). Check material keywords against the bound shader and includes. With --original, compare script execution orders, TMP face metrics, quality-tier URP HDR and renderer bindings, and material texture slots. Read bundle data in bounded slices.");
            return 0;
        }
        if (verb == "ledger")
        {
            Console.WriteLine("""
                cpp2cs ledger validate --ledger FILE
                cpp2cs ledger record --ledger FILE --from DIR (--token TOKEN --fingerprint HASH --status STATUS --reason TEXT [--category TAG] | --from-tsv FILE)
                cpp2cs ledger prune --ledger FILE --from DIR
                Use a verify --ledger report. STATUS: intentional-port, verified-equivalent or detector-edge.
                """);
            return 0;
        }
        string usage = verb switch
        {
            "inspect" => "[--project DIR [--out DIR]] [--coupling PREFIX]... [--summary [--json]]",
            "dummy" => "--out DIR",
            "scaffold" => "--out DIR [--script-identity-map]",
            "slice" => "[--method KEY]... [--methods-file FILE] [--out DIR] [--compact] [--pseudo] [--context]",
            "verify-dynamic" => "(--assemblies DIR | --in DIR) [--method KEY] [--cases 100] [--seed 1] [--max-instructions 100000] [--float-ulp 0] [--float-epsilon 0] [--unicorn PATH] [--json FILE] [--classify-only] [--require-coverage]",
            "check-method" => "(--in SRC | --assemblies DIR) (--stdio | --method KEY) [--assembly-alias OldName=NewName]... [--config FILE] [--include-debug] [--check-float-multiplicity] [--check-extra-game-calls] [--timings]",
            "apply" => "--out DIR (--method KEY [--candidate FILE] | --candidates FILE) [--config FILE] [--include-debug] [--check-float-multiplicity] [--check-extra-game-calls]",
            "lift" => "--out DIR [--method KEY] [--tier 0|1|2] [--fill-stubs] [--stats] [--chat-client auto|codex|pi|claude|ollama|openai|ASSEMBLY_PATH#FULL_TYPE] [--model ID] [--cache FILE] [--attempts 2|3] [--config FILE] [--script-identity-map] [--include-debug] [--check-float-multiplicity] [--check-extra-game-calls]",
            _ =>
                "[--only-assemblies NAME[,NAME]...] [--scope-trims FILE] --out DIR [--method KEY | --type NAME... | --type-prefix PREFIX...] [--assemblies DIR] [--assembly-alias OldName=NewName]... [--config FILE] [--baseline FILE] [--write-baseline FILE] [--include-debug] [--check-float-multiplicity] [--check-extra-game-calls]",
        };
        if (verb is "inspect" or "slice" or "lift" or "apply" or "verify") usage += " [--timings]";
        if (verb is "verify" or "check-method") usage += " [--ledger FILE [--fail-on-expired]" + (verb == "check-method" ? " [--out DIR]" : "") + "]";
        Console.WriteLine(
            $"cpp2cs {verb} --binary FILE --metadata FILE {(verb == "dummy" ? "" : "[--reference DIR] [--dummy DIR] ")}{(verb == "slice" ? "" : "[--assembly NAME]... ")}{usage}"
        );
        if (verb == "slice")
            Console.WriteLine("Use --pseudo for pseudo-C with native unknowns and MoveNext phases. Add --context for scoped fields, enum values, signatures and generated members.");
        if (verb == "dummy")
            Console.WriteLine("For v27 and v27.1, omit custom attribute values that only native code supplies.");
        if (verb is "inspect" or "slice" or "lift" or "apply" or "verify")
            Console.WriteLine("Use --timings for stage times in milliseconds on stderr.");
        if (verb == "lift")
            Console.WriteLine("Use --tier 0 for offline leaves or --tier 1 for offline structured bodies. Use --tier 0 --fill-stubs or --tier 1 --fill-stubs to replace only existing placeholders. Chat repair requires --tier 1 or 2 and --chat-client.\nOffline --stats counts one rejection per concrete method not lifted. Declaration checks can remain open for lifted bodies.");
        if (verb == "verify-dynamic")
            Console.WriteLine("Use only trusted sources, assemblies and dependencies, even with --classify-only. Classification can compile and load assemblies. It does not invoke candidates or load Unicorn.\nCompare returns and mutations on Win64 PE, AArch64 ELF and arm64 Mach-O (thin or universal). Support read-only constants, bounded direct and concrete virtual calls, named scalar math, structs, plain objects, strings and arrays of rank 1 to 3. Execution requires Unicorn 2 and runs managed code in-process without a timeout. --require-coverage rejects skips and empty scopes.");
        if (verb is "verify" or "check-method")
        {
            Console.WriteLine($"Parity policy {ParityOptions.PolicyVersion}, normalization revision {ParityOptions.CurrentNormalization}.");
            Console.WriteLine("Check null replacements and value paths (VALUE_ORIGIN_PATH_MISMATCH) and guarded effects (PREDICATE_EFFECT_MISMATCH). Compare mask polarity, numeric thresholds, unary negation, call-result guards and reversed receivers or literals by truth arm.");
            Console.WriteLine("Match sibling reads (FIELD_IDENTITY_MISMATCH) and stores on guarded exits (GUARDED_FIELD_WRITE_MISMATCH).");
            Console.WriteLine("Compare inclusive and exclusive integer and floating-point bounds, indexed equality and comparator signs (COMPARE_DIRECTION_MISMATCH). Check arithmetic expressions, unary negation at calls and dropped factors (ARITHMETIC_OP_MISMATCH).");
            Console.WriteLine("Check call and field write order on straight-line and guarded paths (EFFECT_ORDER_MISMATCH). Pair unique callbacks by parent or paired state machine, registration slot and delegate signature.");
            Console.WriteLine("Compare guarded Boolean and small integer exits (RETURN_CONST_MISMATCH) and continuations to matched calls (PREDICATE_EFFECT_MISMATCH).");
            Console.WriteLine("Check comparator operands and dominant signs (COMPARE_DIRECTION_MISMATCH). Compare append with constant insertion positions (COLLECTION_ORDER_MISMATCH).");
            Console.WriteLine("Replay local argument paths through loops and branches. Check string keys, numeric literals and field or getter identity (FIELD_IDENTITY_MISMATCH).");
            Console.WriteLine("Check sorting, insertion order and indexed loop direction (COLLECTION_ORDER_MISMATCH), iterator exits and null fallbacks (CONTROL_EXIT_MISMATCH).");
            Console.WriteLine("Compare component type arguments across calls (GENERIC_COMP_MISMATCH). Check reversed receiver, argument and array element origins (CALL_ORIGIN_SWAP).");
            Console.WriteLine("Check Boolean, integer and nonempty string literals at aligned calls (BOOL_ARG_INVERSION, CALL_SMALL_INT_ARG_MISMATCH, CALL_STRING_ARG_MISMATCH).");
        }
        if (verb == "check-method")
            Console.WriteLine("Preview only. --references is an alias for --reference. Use one JSON object per line: check (method or methods, optional files or paths), reload (optional paths), slice (method) or quit. Paths start at SRC. --timings writes session totals to stderr.");
        if (verb == "verify")
            Console.WriteLine("Use --only-assemblies instead of --assembly for a list of original images (.dll optional). Record all metadataImages.\nUse --scope-trims JSON for approved exclusions. Review scopeTrimmed findings and scopeTrimsSha256. Trims do not prove methods.\nCheck Unity serialized field order (META_SERIALIZED_FIELD_ORDER). Compare integer offsets at calls. Check up to two levels of small same-assembly helpers for missing calls and optional extra game calls.");
        return 0;
    }
}
