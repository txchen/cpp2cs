using System.Text.Json;

namespace Cpp2Cs.Assets;

static class BuiltInPackageGuids
{
    // Verified from Unity Editor BuiltInPackages/com.unity.ugui/Runtime/**/*.cs.meta (2021.3, 2022.3, 6000.3).
    static readonly string[] Ugui =
    [
        "006633c8a6f4ae94aa9babf72234e1a2",
        "020ee4c1798a3d243a4b8cbfee6cac2d",
        "0aaa057ce5566e940b18a0ccd0344693",
        "0cd44c1031e13a943bb63640046fad76",
        "0d0b652f32a2cc243917e4028fa0f046",
        "1344c3c82d62a2a41a3576d8abb8e3ea",
        "13cd966480ec3354bb318ee1aeccff6f",
        "1511ccae7919cfc46b603b9b337fdc94",
        "1aa08ab6e0800fa44ae55d278d1423e3",
        "1ea10891dd782154ca0fb67bce9e6f72",
        "20ff4283f687e044087714f82c4d6d3f",
        "2359c66dee10c454c97f6aea84e3fe22",
        "25b01819c6e1649428db2a9b274cf364",
        "26570be2af04195458e6f1ac1f5c48e0",
        "2a4db7a114972834c8e4117be1d82ba3",
        "2d49b7c1bcd2e07499844da127be038d",
        "2fafe2cfe61f6974895a912c3755e8f1",
        "30649d3a9faa99c48a7b1166b86bf2a0",
        "306cc8c2b49d7114eaa3623786fc2126",
        "31a19414c41e5ae4aae2af33fee712f6",
        "3245ec927659c4140ac4f8d17403cc18",
        "3312d7739989d2b4e91e6319e9a96d76",
        "3550d8ec6f29ab34d895ae9a43d560c2",
        "368d3a0498e78014da578aa5f45e2797",
        "371b6b9c8adc50745ace66a6fdf67481",
        "39ab466162988eb4f83443f911bbf5c8",
        "3fa274f26b1574c40b949e114327022e",
        "426106349a0ff964fa4e7178c1d3a4f5",
        "445cdcfc747eba94288b97f5869aa2fb",
        "4d2250412b81fe34abf39f246e274479",
        "4e29b1a8efbd4b44bb3f3716e73f07ff",
        "4f231c4fb786f3946a6b90b886c48677",
        "56666c5a40171f54783dd416a44f42bf",
        "59f8146938fff824cb5fd77236b75775",
        "5ebeb75bd91642048bb3f6c1939fde66",
        "5f7201a12d95ffc409449d95f23cf332",
        "61a20120cddc53849bbc10fc805ffe3e",
        "61d491d99e9292c4a81d7d01a74781ea",
        "623c79a1e113b4941afdbfc88d19e8fd",
        "67db9e8f0e2ae9c40bc1e2b64352a6b4",
        "67e3583b91179094094c6a188b232262",
        "69ae55f76840b2849ba56cfb53a17df0",
        "69e3979b7029e8a4da2d96b714ba5c3a",
        "718966f960cb50643986195e5fe953ca",
        "75df57ccb1e44c64085399277405e1ca",
        "76c392e42b5098c458856cdf6ecaaaa1",
        "7a79c4e23d4d4b64bfa5fa9e6671a460",
        "7a98125502f715b4b83cfb77b434e436",
        "7bd96d76711152648a736c4d28d865f2",
        "7be84a49bb2cd7e4a9ed097ba22794d0",
        "7d7bd4bcc815cfb44b9990c29dabdb9f",
        "828075bc53f2de84982a943870529b7b",
        "82bf3f737dec0be43a60891958a8da87",
        "83088ba2132cbc940b7ca0c679a02b0d",
        "85f3c3a3c2623cd4da1661b0479e2ef2",
        "86710e43de46f6f4bac7c8e50813a599",
        "8a410b213209442fb15a69799f0240a5",
        "8a8695521f0d02e499659fee002a26c2",
        "9085046f02f69544eb97fd06b6048fe2",
        "91f495459b6e34f419ac123740d798b1",
        "928dc55e2c8c3ee4dad33b6d561cb6ea",
        "976acc75bfafe594cb01142ba21947be",
        "9f1026265f8e3d54fb6e9f082c43debf",
        "a5c214e5846a99242b348c37e49b2f59",
        "a6238e9452bfc704f82ff36791fe1a45",
        "a8604e8f13b3be84b8bc0c1507d8f3f6",
        "b180fd8310805e44dbbef545d0231418",
        "b9ba34e0b1884454fbc4257260e22b64",
        "bf87e20fb5440ec498f441167b5291f8",
        "bfb788a43e03363419155b8af77da971",
        "c459424081436584c8cec10767f9ac38",
        "c49b4cc203aa6414fae5c798d1d0e7d6",
        "c606041f02fc7d542b1429806872292b",
        "c67ac6e40bbb6fe47a095b949b609ce0",
        "cb7c939a806f03341b682c180dc13f08",
        "cbab8835092323a4389f2dc7d8f6c781",
        "ceb629fc661813d40986b4abbefe72c6",
        "cfabb0440166ab443bba8876756fdfa9",
        "d0b148fe25e99eb48b9724523833bab1",
        "d199490a83bb2b844b9695cbf13b01ef",
        "db7dd43fe1278a9459cd6036f096b91d",
        "dc42784cf147c0c48a680349fa168899",
        "e19747de3f5aca642ab2be37e372fb86",
        "fcae021c30eccf74790a4e816ba97c19",
        "fe87c0e1cc204ed48ad3b37840f39efc"
    ];

    // Verified from Unity Editor BuiltInPackages/com.unity.ugui/Runtime/TMP/**/*.cs.meta (6000.3, shared with com.unity.textmeshpro).
    static readonly string[] TextMeshPro =
    [
        "058cba836c1846c3aa1c5fd2e28aea77",
        "07994bfe8b0e4adb97d706de5dea48d5",
        "0a017569bfe174e4890797b4d64cbabc",
        "11a6a034ab84493cbed6af5ae7aae78b",
        "1c147d10db452eb4b854a35f84472017",
        "202d758d102b6854a9710c8b93db742c",
        "20a9b557a46149dfbfa04a3a7080f5aa",
        "21364f754cf9b9b47a60742332d4af56",
        "2705215ac5b84b70bacc50632be6e391",
        "27df3b12f30d0b74a9b10a3968c402ff",
        "28375447bcea455c9b51a6650b10c9d7",
        "2da0c512f12947e489f739169773d7ca",
        "30bed781e402439ab8ce4e3357708115",
        "322392995be44d23a3c86cfd972f838f",
        "326e2b1b31fc06d4fa884c803b27b46a",
        "32d40088a6124c578ad6b428df586e2e",
        "34e150112c1c42ac83170b52d898e322",
        "3bda1886f58f4e0ab1139400b160c3ee",
        "4877f87131635e6408f8c44e5d86791e",
        "4ac5b6a65aaeb59478e3b78660e9f134",
        "4ae64f3f72004807a9f919f9c27af0db",
        "4f0ca6874aa74540bb3d4fe5a0f86bcc",
        "5143f58107604835ab1a5efa2d8818fd",
        "543674eec776b1442a192c932e6cd9b3",
        "54d21f6ece3b46479f0c328f8c6007e0",
        "5b5c6a576605b3c4aab7d27193785f27",
        "5ea9f573d4b800a49b9d83a1f61c0a88",
        "6366ee97f6b541449155028b9487355a",
        "658c1fb149e7498aa072b0c0f3bf13f0",
        "691db8cb70c4426a8ae718465c21345f",
        "6ad632cbcc87f634d9b86006cdffdaf5",
        "6d9df2bc198c417db00037803568139c",
        "71c1514a6bd24e1e882cebbe1904ce04",
        "77476292f9fa4905a787e6417853846b",
        "77b2d47bca9376f4a8ae69084a485957",
        "79ff392d1bde4ad78a3836a4a480392d",
        "7b743370ac3e4ec2a1668f5455a8ef8a",
        "84a92b25f83d49b9bc132d206b370281",
        "871f8edd56e84b8fb295b10cc3c78f36",
        "87ab1bebe13f41f89d5427e7d2c34d58",
        "90fe1c65e6bb3bc4e90862df7297719e",
        "9541d86e2fd84c1d9990edf0852d74ab",
        "968a09f153574430a6e15ae975145768",
        "96e9072453a441618754c478755b3028",
        "a4bbbb1fed4e2b7448af9313d6d00536",
        "a55fb7b4961a425381d1282fc424f966",
        "aaf9006568d76504f982305b517fb490",
        "ab2114bdc8544297b417dfefe9f1e410",
        "afc31ad767318c9488de260c166cd21d",
        "b458b2c7f196bdc4581b2f9fd6a5d931",
        "b6e75d7f429a4e7e9e1ffb4f85cff49f",
        "c8f647c4cc6a64e4ba36c171768ab9a7",
        "ca819640f53b48919bf7774744f7f15e",
        "cf1fe50a641faac4691bf49eb32ce333",
        "e21bec35f48a44298911b25ead550ce3",
        "e4e0b1de1aee400d81ed4273141e7823",
        "e69259f6ff914146ad610be5491eb44a",
        "effb76e1937b45ff8adf45e51a4c08cf",
        "f4688fdb7df04437aeb418b961361dc5",
        "f695b5f9415c40b39ae877eaff41c96e",
        "fea49a0730244a98bf1087f7ca9410a8"
    ];

    internal sealed record PackageDependency(string Version, string? Hash, bool IsGit);

    public static bool TryReadDependencies(string projectRoot, out Dictionary<string, PackageDependency> dependencies, bool manifestOnly = false)
    {
        dependencies = new Dictionary<string, PackageDependency>(StringComparer.OrdinalIgnoreCase);
        string packages = Path.Combine(projectRoot, "Packages");
        foreach (string path in new[] { Path.Combine(packages, "packages-lock.json"), Path.Combine(packages, "manifest.json") })
        {
            if (manifestOnly && !path.EndsWith("manifest.json", StringComparison.Ordinal)) continue;
            if (!File.Exists(path)) continue;
            JsonDocument document;
            try { document = JsonDocument.Parse(File.ReadAllText(path)); }
            catch (JsonException) { continue; }
            using (document)
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("dependencies", out var deps) ||
                    deps.ValueKind != JsonValueKind.Object) continue;
                foreach (var entry in deps.EnumerateObject())
                {
                    string? version = null, hash = null;
                    bool isGit = false;
                    if (entry.Value.ValueKind == JsonValueKind.String)
                    {
                        version = entry.Value.GetString();
                    }
                    else if (entry.Value.ValueKind == JsonValueKind.Object &&
                             entry.Value.TryGetProperty("version", out var v) &&
                             v.ValueKind == JsonValueKind.String)
                    {
                        version = v.GetString();
                        if (entry.Value.TryGetProperty("source", out var s) && s.ValueKind == JsonValueKind.String &&
                            s.GetString()!.Equals("git", StringComparison.OrdinalIgnoreCase))
                            isGit = true;
                        if (entry.Value.TryGetProperty("hash", out var h) && h.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(h.GetString()))
                            hash = h.GetString();
                    }
                    if (!string.IsNullOrWhiteSpace(version))
                    {
                        if (version.Contains("://", StringComparison.Ordinal) || version.Contains(".git", StringComparison.OrdinalIgnoreCase))
                            isGit = true;
                        if (isGit && hash == null && version.IndexOf('#') is int frag && frag >= 0 && frag + 1 < version.Length)
                        {
                            string rev = version[(frag + 1)..];
                            if (System.Text.RegularExpressions.Regex.IsMatch(rev, @"^[0-9a-fA-F]{7,40}$"))
                                hash = rev;
                        }
                        dependencies[entry.Name] = new(version, hash, isGit);
                    }
                }
                return true;
            }
        }
        return false;
    }

    internal static (string? Name, string? Version) ReadPackageJson(string packageDir)
    {
        string path = Path.Combine(packageDir, "package.json");
        if (!File.Exists(path)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, null);
            string? name = doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            string? version = doc.RootElement.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return (string.IsNullOrWhiteSpace(name) ? null : name, string.IsNullOrWhiteSpace(version) ? null : version);
        }
        catch (JsonException) { return (null, null); }
    }

    static bool IsSemver(string value) =>
        System.Text.RegularExpressions.Regex.IsMatch(value, @"^\d+\.\d+\.\d+(?:[-+].*)?$");

    static bool PackageMatches(string folderKey, string? pkgName, string? pkgVersion, string expectedName, PackageDependency dep)
    {
        if (pkgName != null && !pkgName.Equals(expectedName, StringComparison.OrdinalIgnoreCase))
            return false;
        if (dep.IsGit)
        {
            if (dep.Hash != null)
            {
                int at = folderKey.IndexOf('@');
                if (at < 0 || at + 1 >= folderKey.Length) return false;
                string rev = folderKey[(at + 1)..];
                return rev.Length >= 4 &&
                    (dep.Hash.StartsWith(rev, StringComparison.OrdinalIgnoreCase) ||
                     rev.StartsWith(dep.Hash, StringComparison.OrdinalIgnoreCase));
            }
            return true;
        }
        if (IsSemver(dep.Version))
        {
            if (pkgVersion != null)
                return pkgVersion.Equals(dep.Version, StringComparison.OrdinalIgnoreCase);
            return folderKey.Equals(expectedName + "@" + dep.Version, StringComparison.OrdinalIgnoreCase);
        }
        if (folderKey.Equals(expectedName + "@" + dep.Version, StringComparison.OrdinalIgnoreCase))
            return true;
        if (pkgVersion != null)
            return pkgVersion.Equals(dep.Version, StringComparison.OrdinalIgnoreCase);
        return false;
    }

    internal const string CommonPackage = "com.unity.2d.common";

    internal sealed record PackageFolder(string Directory, string Name, string? Version, string[] Files)
    {
        public string FolderKey => Path.GetFileName(Directory);
    }

    static IEnumerable<PackageFolder> PackageFolders(string root, bool cache)
    {
        var all = AssetPaths.Entries(root, package: true).Where(File.Exists).ToArray();
        if (cache && ReadPackageJson(root) is ({ } name, var version))
        {
            yield return new(root, name, version, all);
            yield break;
        }
        string Folder(string path) =>
            Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar, 2) is [var folder, _] ? folder : "";
        foreach (var group in all.GroupBy(Folder).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            if (group.Key.Length == 0)
            {
                yield return new(root, root, null, group.ToArray());
                continue;
            }
            string directory = Path.Combine(root, group.Key);
            var (pkgName, pkgVersion) = ReadPackageJson(directory);
            string[] parts = group.Key.Split('@', 2);
            if (pkgVersion == null && parts.Length == 2 && IsSemver(parts[1])) pkgVersion = parts[1];
            yield return new(directory, pkgName ?? parts[0], pkgVersion, group.ToArray());
        }
    }

    public static IEnumerable<string> SelectCacheFiles(string cacheRoot, Dictionary<string, PackageDependency>? dependencies) =>
        SelectCachePackages(cacheRoot, dependencies).SelectMany(package => package.Files);

    static IEnumerable<PackageFolder> SelectCachePackages(string cacheRoot, Dictionary<string, PackageDependency>? dependencies,
        bool includeTransitiveCommon = false)
    {
        var packages = PackageFolders(cacheRoot, cache: true);
        if (dependencies == null) return packages;
        var folders = packages.ToLookup(package => package.Name, StringComparer.OrdinalIgnoreCase);
        List<PackageFolder> selected = [];
        foreach (var (name, dep) in dependencies)
        {
            var candidates = folders[name].ToArray();
            var exact = candidates.FirstOrDefault(c =>
                !dep.IsGit &&
                c.FolderKey.Equals(name + "@" + dep.Version, StringComparison.OrdinalIgnoreCase) &&
                (c.Version == null || !IsSemver(dep.Version) || c.Version.Equals(dep.Version, StringComparison.OrdinalIgnoreCase)));
            if (exact != null)
            {
                selected.Add(exact);
                continue;
            }
            var matching = candidates.Where(c => PackageMatches(c.FolderKey, c.Name, c.Version, name, dep)).ToArray();
            if (matching is [var only]) selected.Add(only);
        }
        if (includeTransitiveCommon && !dependencies.ContainsKey(CommonPackage) && folders[CommonPackage].ToArray() is [var installed])
            selected.Add(installed);
        return selected;
    }

    public static IEnumerable<string> SelectProjectPackageFiles(string projectRoot, string? packageCache) =>
        SelectProjectPackages(projectRoot, packageCache).SelectMany(package => package.Files);

    internal static PackageFolder[] SelectProjectPackages(string projectRoot, string? packageCache)
    {
        string packagesDir = Path.Combine(projectRoot, "Packages");
        string libraryDir = Path.Combine(projectRoot, "Library");
        string localCache = Path.Combine(libraryDir, "PackageCache");
        foreach (string dir in new[] { packagesDir, libraryDir, localCache })
            if (new DirectoryInfo(dir).LinkTarget != null)
                throw new InvalidDataException("Use package directories without links.");

        var deps = TryReadDependencies(projectRoot, out var declared) ? declared : null;
        bool manifestOnly = !File.Exists(Path.Combine(packagesDir, "packages-lock.json"));
        List<PackageFolder> packages = [];
        if (Directory.Exists(packagesDir)) packages.AddRange(PackageFolders(packagesDir, cache: false));
        if (Directory.Exists(localCache)) packages.AddRange(SelectCachePackages(localCache, deps, manifestOnly));
        if (packageCache != null) packages.AddRange(SelectCachePackages(packageCache, deps, manifestOnly));
        return packages.DistinctBy(package => package.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static void AddDeclared(string projectRoot, HashSet<string> target)
    {
        if (!TryReadDependencies(projectRoot, out var dependencies)) return;
        if (dependencies.TryGetValue("com.unity.ugui", out var ugui))
        {
            target.UnionWith(Ugui);
            if (int.TryParse(ugui.Version.Split('.', 2)[0], out int major) && major >= 2)
                target.UnionWith(TextMeshPro);
        }
        if (dependencies.ContainsKey("com.unity.textmeshpro"))
            target.UnionWith(TextMeshPro);
    }
}
