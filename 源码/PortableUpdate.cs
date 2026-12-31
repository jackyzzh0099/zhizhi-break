using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace PixelMouse;

internal static class PortableUpdate
{
    internal const string Exe = "吱吱小歇.exe";
    private const string Prefix = ".zhizhi-update-";
    private static readonly string[] Files = ["PixelMouse.dll","PixelMouse.deps.json","PixelMouse.runtimeconfig.json",Exe];
    internal static bool Supported => Path.GetFileName(Environment.ProcessPath) == Exe &&
        Directory.Exists(Path.Combine(AppContext.BaseDirectory,"runtime"));

    // Keep the downloaded ZIP open exclusively until extraction. Only a verified package
    // can start the helper, which runs on its own copy of the bundled desktop runtime.
    internal static async Task Prepare(FileStream zip, Version version, bool restart)
    {
        string stage = Path.Combine(AppContext.BaseDirectory,Prefix + Guid.NewGuid().ToString("N"));
        string helper = Path.Combine(stage,"helper");
        using var ready = new EventWaitHandle(false,EventResetMode.ManualReset,EventName(stage));
        Directory.CreateDirectory(stage);
        try
        {
            await Task.Run(() => Extract(zip,helper,version));
            using var child = Start(helper,"--apply-update",Environment.ProcessId.ToString(),restart ? "restart" : "exit");
            var timer = Stopwatch.StartNew();
            while (!ready.WaitOne(0))
            {
                if (child.HasExited || timer.Elapsed.TotalSeconds >= 30)
                    throw new IOException("更新程序未能启动。");
                await Task.Delay(100);
            }
        }
        catch
        {
            Cleanup(stage);
            throw;
        }
    }

    private static string EventName(string stage) => @"Local\PixelMouse.Ready." + Path.GetFileName(stage);

    private static Process Start(string folder, params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(folder,Exe)) { UseShellExecute = false, WorkingDirectory = folder };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new IOException("启动失败。");
    }

    internal static void Extract(Stream zip, string folder, Version version)
    {
        zip.Position = 0;
        using var archive = new ZipArchive(zip,ZipArchiveMode.Read,leaveOpen:true);
        long remaining = 512L * 1024 * 1024;
        if (archive.Entries.Count > 4096) throw new InvalidDataException("安装包文件过多。");
        foreach (var entry in archive.Entries)
        {
            string name = entry.FullName;
            if (name.Contains('\\') || name.Contains(':') || name.Split('/').Any(part => part is "." or "..") ||
                !(Files.Contains(name) || name == "使用说明.txt" || name.StartsWith("runtime/",StringComparison.Ordinal)) ||
                (remaining -= entry.Length) < 0)
                throw new InvalidDataException("安装包结构异常。");
        }
        archive.ExtractToDirectory(folder);
        if (!Files.All(name => File.Exists(Path.Combine(folder,name))) ||
            !File.Exists(Path.Combine(folder,"runtime","dotnet.exe")) ||
            AssemblyName.GetAssemblyName(Path.Combine(folder,"PixelMouse.dll")).Version?.ToString(3) != version.ToString(3))
            throw new InvalidDataException("安装包内容与发布版本不符。");
    }

    // Runs before the tray singleton. Validate the live parent before acknowledging
    // the handoff. No arbitrary target directory is accepted on the command line.
    internal static int Apply(string pid, bool restart)
    {
        var helper = new DirectoryInfo(AppContext.BaseDirectory);
        if (helper.Name != "helper" || helper.Parent is not { } stage || !IsStage(stage.Name) ||
            stage.Parent is not { } root || !int.TryParse(pid,out int id)) return 1;
        string incoming = Path.Combine(stage.FullName,"incoming");
        string backup = Path.Combine(stage.FullName,"backup");
        bool exited = false;
        try
        {
            using var parent = Process.GetProcessById(id);
            if (!string.Equals(parent.MainModule?.FileName,Path.Combine(root.FullName,Exe),StringComparison.OrdinalIgnoreCase) ||
                AssemblyName.GetAssemblyName(Path.Combine(root.FullName,"PixelMouse.dll")).Version >= GitHubRelease.Current)
                return 1;
            using var ready = EventWaitHandle.OpenExisting(EventName(stage.FullName));
            // Windows locks the running helper and its runtime, so prepare a separate
            // tree on the destination volume before allowing the tray process to exit.
            foreach (var file in Directory.EnumerateFiles(helper.FullName,"*",SearchOption.AllDirectories))
            {
                string target = Path.Combine(incoming,Path.GetRelativePath(helper.FullName,file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file,target);
            }
            ready.Set();
            if (!parent.WaitForExit(30000)) return 1;
            exited = true;
            Replace(root.FullName,incoming,backup,() =>
            {
                if (!restart) return;
                using var next = Start(root.FullName,"--tray");
                if (next.WaitForExit(2500) && next.ExitCode != 0) throw new IOException("新版启动失败。");
            });
            return 0;
        }
        catch (Exception error)
        {
            try
            {
                File.WriteAllText(Path.Combine(stage.FullName,"failure.txt"),error.Message);
                if (restart && exited && !Directory.Exists(backup) && File.Exists(Path.Combine(root.FullName,Exe)))
                    Start(root.FullName,"--tray").Dispose();
            }
            catch { /* Leave the backup for manual recovery. */ }
            return 1;
        }
    }

    internal static void Replace(string root, string incoming, string backup, Action launch)
    {
        var names = new List<string> { "runtime" };
        if (File.Exists(Path.Combine(incoming,"使用说明.txt"))) names.Add("使用说明.txt");
        names.AddRange(Files);
        Directory.CreateDirectory(backup);
        var undo = new Stack<Action>();
        static void Rename(string source, string destination)
        {
            if (Directory.Exists(source)) Directory.Move(source,destination);
            else File.Move(source,destination);
        }
        void Move(string source, string destination)
        {
            Rename(source,destination);
            undo.Push(() => Rename(destination,source));
        }
        try
        {
            foreach (string name in names)
            {
                string current = Path.Combine(root,name);
                if (name == "runtime" ? Directory.Exists(current) : File.Exists(current)) Move(current,Path.Combine(backup,name));
                Move(Path.Combine(incoming,name),current);
            }
            launch();
        }
        catch
        {
            Exception? failure = null;
            while (undo.TryPop(out var revert))
            {
                try { revert(); }
                catch (Exception error) { failure ??= error; }
            }
            if (failure != null) throw new IOException("自动还原失败，已保留备份。",failure);
            Directory.Delete(backup);
            throw;
        }
        Cleanup(backup);
    }

    private static bool IsStage(string name) => name.StartsWith(Prefix,StringComparison.Ordinal) &&
        Guid.TryParseExact(name[Prefix.Length..],"N",out _);

    internal static bool CleanPrevious()
    {
        bool failed = false;
        try
        {
            foreach (var stage in new DirectoryInfo(AppContext.BaseDirectory).EnumerateDirectories(Prefix + "*"))
            {
                if (!IsStage(stage.Name) || stage.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                failed |= File.Exists(Path.Combine(stage.FullName,"failure.txt"));
                _ = Task.Run(() => CleanWhenIdle(stage.FullName));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return failed;
    }

    private static async Task CleanWhenIdle(string stage)
    {
        // A restarted tray can reach startup while the helper still holds its runtime.
        for (int i = 0; i < 30; i++)
        {
            if (!EventWaitHandle.TryOpenExisting(EventName(stage),out var active))
            {
                if (!Directory.Exists(Path.Combine(stage,"backup"))) Cleanup(stage);
                return;
            }
            active.Dispose();
            await Task.Delay(1000);
        }
    }

    private static void Cleanup(string path)
    {
        try { Directory.Delete(path,true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
