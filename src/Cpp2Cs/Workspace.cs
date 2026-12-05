namespace Cpp2Cs;

static class Workspace
{
    public static void WriteFile(string path, ReadOnlySpan<byte> bytes)
    {
        string stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(stage, bytes);
            File.Move(stage, path, true);
        }
        finally
        {
            File.Delete(stage);
        }
    }

    public static void Publish(
        string directory,
        string relativeSource,
        string text,
        string image,
        byte[] assembly
    ) => Publish(directory, new Dictionary<string, byte[]> { [relativeSource] = System.Text.Encoding.UTF8.GetBytes(text), [image] = assembly });

    public static void Publish(string directory, IReadOnlyDictionary<string, byte[]> files)
    {
        string stage = Directory
            .CreateDirectory(Path.Combine(directory, $".verified-{Guid.NewGuid():N}"))
            .FullName;
        try
        {
            foreach (var (name, bytes) in files)
            {
                string target = Path.Combine(stage, name);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, bytes);
            }
            Directory.Move(stage, Path.Combine(directory, "verified"));
        }
        finally
        {
            if (Directory.Exists(stage))
                Directory.Delete(stage, true);
        }
    }
}
