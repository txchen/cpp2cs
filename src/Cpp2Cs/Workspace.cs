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
    )
    {
        string stage = Directory
            .CreateDirectory(Path.Combine(directory, $".verified-{Guid.NewGuid():N}"))
            .FullName;
        try
        {
            string target = Path.Combine(stage, relativeSource);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, text);
            File.WriteAllBytes(Path.Combine(stage, image), assembly);
            Directory.Move(stage, Path.Combine(directory, "verified"));
        }
        finally
        {
            if (Directory.Exists(stage))
                Directory.Delete(stage, true);
        }
    }
}
