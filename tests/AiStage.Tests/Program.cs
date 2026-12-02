using System.Text.Json;

namespace AiStage.Tests;

/// <summary>Doubles as a stand-in executable that records how it was launched.</summary>
internal static class Program
{
    public static void Main(string[] args)
    {
        string json = JsonSerializer.Serialize(new
        {
            Instructions = Environment.GetEnvironmentVariable("COPILOT_CUSTOM_INSTRUCTIONS_DIRS"),
            Setup = Environment.GetEnvironmentVariable("KANBAN_PROBE_SETUP"),
            Arguments = args,
        });
        int capture = Array.IndexOf(args, "--record-launch");
        if (capture >= 0)
        {
            if (capture + 1 >= args.Length)
                throw new ArgumentException("--record-launch requires an output path.");
            File.WriteAllText(args[capture + 1], json);
        }
        Console.Write(json);
    }
}
