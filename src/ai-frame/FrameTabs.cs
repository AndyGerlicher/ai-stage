namespace AiFrame;

internal enum FrameTab { Agent, Console, Board }

internal static class FrameTabs
{
    /// <summary>The tab Ctrl+Tab (or Ctrl+Shift+Tab when <paramref name="reverse"/>) moves to.</summary>
    public static FrameTab Next(FrameTab current, bool reverse, bool hasBoard)
    {
        int count = hasBoard ? 3 : 2;
        return (FrameTab)(((int)current + (reverse ? count - 1 : 1)) % count);
    }
}
