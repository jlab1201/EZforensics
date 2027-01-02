/// <summary>
/// Stands in for the AWS CLI (never contacts anything). "configure list-profiles" prints two profiles, then the AWS_ variables it was given.
/// With an "answers" folder next to the program, a command answers with <c>answers\&lt;region&gt;\&lt;service&gt;-&lt;command&gt;[\&lt;escaped id&gt;]</c>:
/// <c>.json</c> is printed; <c>.err</c> goes to stderr with its %VARIABLES% filled in, exit code 254; <c>.hang</c> never ends; <c>.expire</c> ends
/// the access for this and every later command; <c>.throttle</c> holds how many more calls are refused as too many. A very long id is left out.
/// No file: nothing is printed, exit code 0. Every command line is written to "calls".
/// </summary>
internal static class FakeAwsTool
{
    private static readonly string Answers = Path.Combine(AppContext.BaseDirectory, "answers"), Calls = Path.Combine(AppContext.BaseDirectory, "calls");

    public static bool Handles(string[] args) => args is ["configure", "list-profiles"] || Directory.Exists(Answers);

    public static int Run(string[] args)
    {
        if (Directory.Exists(Answers)) return Answer(args);
        Console.WriteLine("default");
        Console.WriteLine("alpha");
        foreach (var name in Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(k => k.StartsWith("AWS_", StringComparison.OrdinalIgnoreCase)))
            Console.WriteLine(name);
        return 0;
    }

    private static int Answer(string[] args)
    {
        Directory.CreateDirectory(Calls);
        // appears complete: a test lists and reads the calls while they are being made
        var call = $"{Environment.ProcessId}-{Guid.NewGuid():N}";
        var unfinished = Path.Combine(AppContext.BaseDirectory, call + ".tmp");
        File.WriteAllLines(unfinished, args);
        File.Move(unfinished, Path.Combine(Calls, call));
        var file = Path.Combine(Answers, args[Array.IndexOf(args, "--region") + 1], args[0] + "-" + args[1]);
        if (args.Skip(2).FirstOrDefault(a => a.Contains('=')) is { } id && Uri.EscapeDataString(id[(id.IndexOf('=') + 1)..]) is { Length: < 200 } name)
            file = Path.Combine(file, name);

        var expired = Path.Combine(Calls, "expired");
        if (File.Exists(file + ".expire")) File.WriteAllText(expired, "");
        if (File.Exists(expired)) return Error("\nAn error occurred (ExpiredToken) when calling the Any operation: The security token included in the request is expired");
        if (File.Exists(file + ".hang")) Thread.Sleep(Timeout.Infinite);
        if (File.Exists(file + ".throttle") && int.Parse(File.ReadAllText(file + ".throttle")) is > 0 and var left)
        {
            File.WriteAllText(file + ".throttle", (left - 1).ToString());
            return Error("\nAn error occurred (ThrottlingException) when calling the Any operation (reached max retries: 4): Rate exceeded");
        }
        if (File.Exists(file + ".err")) return Error(Environment.ExpandEnvironmentVariables(File.ReadAllText(file + ".err")));
        if (File.Exists(file + ".json")) Console.Write(File.ReadAllText(file + ".json"));
        return 0;
    }

    private static int Error(string text)
    {
        Console.Error.WriteLine(text);
        return 254;
    }
}
