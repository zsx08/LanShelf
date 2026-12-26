using System.IO;
using System.Security.Cryptography;

namespace LanShelf.Windows;

// The database and identity stay in the private profile. Switch blob roots only on startup.
internal static class CacheLocation
{
    internal static string Open(string root, string device, ShelfSettings settings)
    {
        var pointer = Path.Combine(root, "active-cache.txt");
        var current = File.Exists(pointer) ? File.ReadAllText(pointer) : "";
        if (current.Length>0 && !Directory.Exists(Path.Combine(current,"LanShelf-"+device)))
            throw new IOException("找不到当前缓存，请先恢复缓存目录或磁盘连接。");
        var old = Resolve(current, root, device);
        var target = settings.Value.CacheHome;
        if (string.Equals(current, target, StringComparison.OrdinalIgnoreCase)) return old;
        try
        {
            var next = Resolve(target, root, device);
            var source = Path.Combine(old, "blobs");
            var destination = Directory.CreateDirectory(Path.Combine(next,"blobs")).FullName;
            if (Directory.Exists(source))
            {
                foreach (var path in Directory.EnumerateFiles(source))
                {
                    var hash = Path.GetFileName(path);
                    if (!ShelfRecord.IsHex(hash,64)) continue;
                    if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                        throw new IOException("缓存不允许符号链接。");
                    var file = Path.Combine(destination,hash);
                    if (File.Exists(file))
                    {
                        Verify(file,hash);
                        continue;
                    }
                    var temp = Path.Combine(destination,Guid.NewGuid().ToString("N")+".part");
                    try
                    {
                        File.Copy(path,temp);
                        Verify(temp,hash);
                        File.Move(temp,file);
                    }
                    finally { File.Delete(temp); }
                }
            }
            var pending = pointer+"."+Guid.NewGuid().ToString("N");
            File.WriteAllText(pending,target);
            File.Move(pending,pointer,true);
            // Old verified data is retained as a backup, never recursively delete a chosen directory.
            return next;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            settings.Save(settings.Value with { CacheHome=current });
            settings.Warning="迁移未完成，已保留原缓存。请检查空间、访问权限和文件完整性。";
            return old;
        }
    }

    private static string Resolve(string parent,string root,string device)
    {
        if (string.IsNullOrEmpty(parent)) return root;
        if (!Path.IsPathFullyQualified(parent) || new DriveInfo(Path.GetPathRoot(parent)!).DriveType!=DriveType.Fixed)
            throw new IOException("请选择本地固定磁盘。");
        var folder=Path.Combine(parent,"LanShelf-"+device);
        var marker=Path.Combine(folder,"owner.txt");
        if (!Directory.Exists(folder))
        {
            Directory.CreateDirectory(folder);
            using var stream=new FileStream(marker,FileMode.CreateNew,FileAccess.Write);
            stream.Write(System.Text.Encoding.ASCII.GetBytes(device));
        }
        if (!File.Exists(marker) || File.ReadAllText(marker)!=device)
            throw new IOException("缓存目录归属不匹配。");
        foreach (var sub in new[]{folder,Path.Combine(folder,"blobs"),Path.Combine(folder,"stage")})
            if (Directory.Exists(sub) && File.GetAttributes(sub).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("缓存目录不支持链接。");
        return folder;
    }

    private static void Verify(string path,string hash)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("无效的缓存目标。");
        using var input=File.OpenRead(path);
        if (Convert.ToHexString(SHA256.HashData(input))!=hash) throw new IOException("缓存迁移校验失败。");
    }
}
