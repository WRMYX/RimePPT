using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace RimePPT.Core;

internal static class AppLog
{
#if LOG_TEST
    internal static readonly string Root = Path.Combine(Path.GetTempPath(), "RimePPT-LogTest-"+Guid.NewGuid().ToString("N"));
#else
    internal static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RimePPT", "Logs");
#endif
    internal static string FilePath(string category) => Path.Combine(Root, DateTime.Now.ToString("yyyy-MM-dd"), category + (category == "InkEvents" ? ".jsonl" : ".log"));
    static readonly object Gate = new();
    const int MB = 1024 * 1024;
    static readonly Channel<(string Name,string Line)> Queue = Channel.CreateBounded<(string,string)>(1024);
#if !LOG_TEST
    static AppLog() => _ = Task.Run(Drain);
#endif
    internal static void Write(string name, string line) => Queue.Writer.TryWrite((name, line.Length > 16384 ? line[..16384] + "\n" : line));
    internal static void Emergency(string line) { try { Append("Application",line); } catch { } }

    internal static void Append(string name,string text)
    {
        lock (Gate)
        {
            string path = FilePath(name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) && new FileInfo(path).Length + Encoding.UTF8.GetByteCount(text) > 5*MB)
                File.Move(path, path+".previous", true);
            File.AppendAllText(path,text);
        }
    }

    static async Task Drain()
    {
        try
        {
            foreach (var (old,name) in new[]{("app.log","Application"),("com.log","PowerPoint"),("startup.log","Startup"),("ink.jsonl","InkEvents")})
            {
                var f = new FileInfo(Path.Combine(Path.GetTempPath(),"rimeppt_"+old));
                if (f.Exists && f.Length < 5*MB && !f.Attributes.HasFlag(FileAttributes.ReparsePoint) && f.LastWriteTime > DateTime.Now.AddDays(-30))
                {
                    string dir = Path.Combine(Root,f.LastWriteTime.ToString("yyyy-MM-dd"));
                    Directory.CreateDirectory(dir);
                    var target = Path.Combine(dir, name+".legacy.log");
                    if (!File.Exists(target)) f.CopyTo(target);
                }
            }
        } catch { }
        DateTime next = DateTime.MinValue;
        while (await Queue.Reader.WaitToReadAsync())
        {
            try
            {
                if (DateTime.UtcNow >= next) { next = DateTime.UtcNow.AddMinutes(5); Clean(false); }
                await Task.Delay(80);
                var batch = new System.Collections.Generic.Dictionary<string,StringBuilder>();
                for (int i=0;i<128 && Queue.Reader.TryRead(out var entry);i++)
                {
                    if (!batch.TryGetValue(entry.Name,out var b)) batch[entry.Name] = b = new();
                    b.Append(entry.Line);
                }
                foreach (var item in batch) Append(item.Key,item.Value.ToString());
            }
            catch { /* 诊断失败不影响放映 */ }
        }
    }

    static FileInfo[] Files()
    {
        Directory.CreateDirectory(Root);
        return new DirectoryInfo(Root).EnumerateFiles("*",new EnumerationOptions { RecurseSubdirectories=true, MaxRecursionDepth=1, AttributesToSkip=FileAttributes.ReparsePoint })
            .Where(f=>(f.Extension is ".log" or ".jsonl" or ".previous") && DateTime.TryParseExact(f.Directory!.Name,"yyyy-MM-dd",null,System.Globalization.DateTimeStyles.None,out _))
            .OrderByDescending(f=>f.LastWriteTimeUtc).ToArray();
    }
    internal static long Clean(bool history)
    {
        long kept=0;
        foreach (var f in Files())
        {
            if ((history && f.LastWriteTime.Date < DateTime.Today) || f.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-30) || kept+f.Length>100*MB)
            {
                try { lock(Gate) f.Delete(); } catch(IOException) { }
            }
            else kept+=f.Length;
        }
        foreach(var dir in new DirectoryInfo(Root).EnumerateDirectories())
            if (DateTime.TryParseExact(dir.Name,"yyyy-MM-dd",null,System.Globalization.DateTimeStyles.None,out _) &&
                !dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                try { if(!dir.EnumerateFileSystemInfos().Any())dir.Delete(); } catch(IOException) { }
        return kept;
    }

    internal static string Redact(string line)
    {
        if (line.Contains("://") || line.Contains(@"\\") || Regex.IsMatch(line,@"(?i)token|authorization|password|cookie|secret|bearer|credential|api.key|\.ppt|\.dps|\.odp|@")) return "[已隐藏敏感行]";
        line = Regex.Replace(line,@"(?i)(?:[a-z]:[\\/]|\\\\|file:/).*","[路径]");
        foreach(var value in new[]{Environment.UserName,Environment.MachineName})
            if(value.Length>0) line=line.Replace(value,"[隐藏]",StringComparison.OrdinalIgnoreCase);
        return line;
    }

    internal static string Export(string directory)
    {
        Directory.CreateDirectory(directory);
        string path=Path.Combine(directory,$"RimePPT-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.zip");
        using var archive=ZipFile.Open(path,ZipArchiveMode.Create);
        int remaining=4*MB;
        foreach(var file in Files().Where(f=>!f.Name.Contains(".legacy.")).Take(16))
        {
            if (remaining<=0) break;
            using var stream=new FileStream(file.FullName,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            using var reader=new StreamReader(stream);
            if (stream.Length>256*1024) { stream.Seek(-256*1024,SeekOrigin.End); reader.ReadLine(); }
            using var writer=new StreamWriter(archive.CreateEntry(file.Directory!.Name+"/"+file.Name).Open());
            while(reader.ReadLine() is string line)
            {
                string clean=Redact(line);
                remaining-=Encoding.UTF8.GetByteCount(clean)+2;
                if(remaining<=0) break;
                writer.WriteLine(clean);
            }
        }
        return path;
    }
}
