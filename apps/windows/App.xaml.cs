using System.IO;
using System.Windows;

namespace LanShelf.Windows;

public partial class App : Application
{
    private FileStream? instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        base.OnStartup(e);
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LanShelf", "Validation");
        var isolated = false;
        if (e.Args is ["--data-dir", var path])
        {
            root = Path.GetFullPath(path);
            isolated = true;
        }
        try
        {
            Directory.CreateDirectory(root);
            var marker = Path.Combine(root,"profile.id");
            if (!isolated && File.Exists(marker))
            {
                if (!Guid.TryParseExact(File.ReadAllText(marker),"N",out var profile)) throw new IOException("身份目录无效");
                root = Path.Combine(root,profile.ToString("N"));
                Directory.CreateDirectory(root);
            }
            instance = new FileStream(Path.Combine(root, "instance.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show("这个中转栏已有实例正在使用，或当前用户无法写入本地缓存。", "LanShelf");
            Shutdown(1);
            return;
        }
        var shelf = new ShelfWindow(new LocalShelf(root), root, isolated, e.Args is ["--startup"]);
        MainWindow = shelf;
        shelf.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        instance?.Dispose();
        base.OnExit(e);
    }
}
