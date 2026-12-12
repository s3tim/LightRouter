using System.Text;
using LightRouter.Hosting;

namespace LightRouter;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            return AppBootstrap.Run(args);
        }
        catch (Exception ex)
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LightRouter");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "lightrouter.log"),
                    $"{DateTimeOffset.Now:O} FATAL unhandled: {ex}\n", Encoding.UTF8);
            }
            catch { }
            return 1;
        }
    }
}
