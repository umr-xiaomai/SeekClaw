namespace SeekClaw.Cli.Ui;

internal readonly record struct TerminalSize(int Width, int Height)
{
    public static TerminalSize Read()
    {
        try
        {
            var width = Console.WindowWidth;
            var height = Console.WindowHeight;
            return new(width > 0 ? width : 80, height > 0 ? height : 25);
        }
        catch (IOException)
        {
            return new(80, 25);
        }
    }

    // Read before starting the editor on Unix, where Console uses a terminal query.
    // On Windows the cursor and window origin come from the console buffer.
    public static int? ReadCursorRow()
    {
        if (Console.IsOutputRedirected || Console.IsInputRedirected) return null;
        try
        {
            var (_, top) = Console.GetCursorPosition();
            return OperatingSystem.IsWindows() ? top - Console.WindowTop : top;
        }
        catch (IOException)
        {
            return null;
        }
    }
}
