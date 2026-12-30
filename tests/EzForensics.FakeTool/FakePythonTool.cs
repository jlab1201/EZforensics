/// <summary>Stands in for the Python that sets up Prowler: "-m venv &lt;dir&gt;" and "-m pip install ..." leave the files the real ones do. Nothing is downloaded.</summary>
internal static class FakePythonTool
{
    public static bool Handles(string[] args) => args is ["-m", "venv", _] or ["-m", "pip", "install", ..];

    public static int Run(string[] args)
    {
        var here = AppContext.BaseDirectory;
        if (args[1] == "venv")
        {
            var scripts = Directory.CreateDirectory(Path.Combine(args[2], "Scripts")).FullName;
            foreach (var file in Directory.GetFiles(here)) File.Copy(file, Path.Combine(scripts, Path.GetFileName(file)));
            File.Copy(Environment.ProcessPath!, Path.Combine(scripts, "python.exe"));
            return 0;
        }
        Console.WriteLine("Collecting packages");
        if (!args.Contains("--no-build-isolation")) return 0;
        File.WriteAllText(Path.Combine(here, "prowler.exe"), "");
        var version = File.ReadAllLines(args[^1]).Single(l => l.StartsWith("prowler==")).Split("==")[1].Split(' ')[0];
        Directory.CreateDirectory(Path.Combine(here, "..", "Lib", "site-packages", $"prowler-{version}.dist-info"));
        return 0;
    }
}
