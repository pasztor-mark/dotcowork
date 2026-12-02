using System.Text;

namespace Dwa.Client.Cli;

public static class Tty
{
    public static bool IsInteractive()
    {
#if DEBUG
        if (Environment.GetEnvironmentVariable("DWA_ALLOW_NONINTERACTIVE_FOR_TESTS") == "1") return true;
#endif
        return !Console.IsInputRedirected && !Console.IsOutputRedirected;
    }

    public static string ReadHidden(string prompt)
    {
        if (!IsInteractive()) throw new InvalidOperationException("no interactive terminal");
        Console.Error.Write(prompt);
        var text = new StringBuilder();
        var restore = Console.TreatControlCAsInput;
        Console.TreatControlCAsInput = true;
        try
        {
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter) break;
                if (key.Key == ConsoleKey.C && key.Modifiers.HasFlag(ConsoleModifiers.Control)) throw new OperationCanceledException();
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (text.Length > 0) text.Length--;
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    text.Append(key.KeyChar);
                }
            }
        }
        finally
        {
            Console.TreatControlCAsInput = restore;
            Console.Error.WriteLine();
        }
        return text.ToString();
    }
}
