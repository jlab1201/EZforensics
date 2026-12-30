using System.Diagnostics;

/// <summary>
/// Stands in for Prowler (never contacts anything): "aws ... --output-directory &lt;dir&gt; --output-filename &lt;name&gt;". It writes its arguments
/// and environment to "prowler-args" and "prowler-env" next to the program, creates the empty "compliance" folder the real one does, and then
/// follows "prowler-script", a line at a time: "print &lt;text&gt;" and "error &lt;text&gt;" (%VARIABLES% filled in), "temp &lt;file&gt;" writes a file
/// into TEMP, "results" copies "prowler-results.json" into the output folder, "child" starts a process that stays, "hang", "exit &lt;code&gt;",
/// "switch" makes it another account's access, "expire" ends the access of the fake AWS CLI, "silence" makes it stop answering who the access belongs to.
/// </summary>
internal static class FakeProwlerTool
{
    public static bool Handles(string[] args) => args.Length > 0 && args[0] == "aws" && args.Contains("--output-formats");

    public static int Run(string[] args)
    {
        var here = AppContext.BaseDirectory;
        string Option(string name) => args[Array.IndexOf(args, name) + 1];
        var (dir, name) = (Option("--output-directory"), Option("--output-filename"));
        File.WriteAllLines(Path.Combine(here, "prowler-args"), args);
        File.WriteAllLines(Path.Combine(here, "prowler-env"),
            Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().Select(e => $"{e.Key}={e.Value}"));
        Directory.CreateDirectory(Path.Combine(dir, "compliance"));

        foreach (var line in File.ReadAllLines(Path.Combine(here, "prowler-script")))
        {
            var (what, text) = line.Split(' ', 2) is [var w, var t] ? (w, t) : (line, "");
            switch (what)
            {
                case "print": Console.WriteLine(Environment.ExpandEnvironmentVariables(text)); break;
                case "error": Console.Error.WriteLine(Environment.ExpandEnvironmentVariables(text)); break;
                case "temp": File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("TEMP")!, text), "lambda code"); break;
                case "results": File.Copy(Path.Combine(here, "prowler-results.json"), Path.Combine(dir, name + ".ocsf.json")); break;
                case "child":
                    var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
                    psi.ArgumentList.Add("--hang");
                    File.WriteAllText(Path.Combine(here, "prowler-child"), Process.Start(psi)!.Id.ToString());
                    break;
                case "hang": Console.Out.Flush(); Thread.Sleep(Timeout.Infinite); break;
                case "expire":
                    File.WriteAllText(Path.Combine(here, "answers", "us-east-1", "sts-get-caller-identity.err"),
                        "An error occurred (ExpiredToken) when calling the GetCallerIdentity operation: The security token included in the request is expired");
                    break;
                case "switch":
                    File.WriteAllText(Path.Combine(here, "answers", "us-east-1", "sts-get-caller-identity.json"), """{"Account":"999999999999","Arn":"arn:aws:iam::999999999999:user/scan"}""");
                    break;
                case "silence": File.WriteAllText(Path.Combine(here, "answers", "us-east-1", "sts-get-caller-identity.hang"), ""); break;
                case "exit": return int.Parse(text);
            }
        }
        return 0;
    }
}
