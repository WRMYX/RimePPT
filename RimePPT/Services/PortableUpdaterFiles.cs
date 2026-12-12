using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace RimePPT.Services;

internal static class PortableUpdaterFiles
{
    public static string Prepare(string installation, string destination)
    {
        string updater = Path.Combine(installation, "Updater");
        string layout = Path.Combine(updater, "layout.json");
        if (File.Exists(layout))
        {
            using var manifest = JsonDocument.Parse(File.ReadAllBytes(layout));
            foreach (var file in manifest.RootElement.GetProperty("files").EnumerateArray())
            {
                string path = file.GetProperty("path").GetString() ?? throw new InvalidDataException("更新器清单缺少文件路径。");
                string source = Resolve(file.GetProperty("shared").GetBoolean() ? installation : updater, path);
                string copy = Resolve(destination, path);
                CopyFile(source, copy);
                using var contents = File.OpenRead(copy);
                if (!string.Equals(Convert.ToHexString(SHA256.HashData(contents)), file.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"更新器文件校验失败：{path}");
            }
        }
        else
        {
            foreach (string file in Directory.GetFiles(updater, "*", SearchOption.AllDirectories))
                CopyFile(file, Resolve(destination, Path.GetRelativePath(updater, file)));
        }

        string executable = Path.Combine(destination, "RimePPT.Updater.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("找不到更新进度程序。", executable);
        return executable;
    }

    private static string Resolve(string root, string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Contains(':')) throw new InvalidDataException("更新器清单包含无效路径。");
        string path = Path.GetFullPath(relative, root);
        string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || path.Length == prefix.Length)
            throw new InvalidDataException("更新器清单包含无效路径。");
        return path;
    }

    private static void CopyFile(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, overwrite: false);
    }
}
