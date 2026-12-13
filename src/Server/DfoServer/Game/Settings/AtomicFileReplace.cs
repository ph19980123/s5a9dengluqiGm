namespace DfoServer.Game.Settings;

// Windows 上连续原子替换可能遇到索引或实时扫描的短暂共享冲突。
internal static class AtomicFileReplace
{
    internal static void Move(string temporary, string target)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temporary, target, overwrite: true);
                return;
            }
            catch (Exception error) when (OperatingSystem.IsWindows() && attempt < 15 && !Directory.Exists(target) &&
                (error is UnauthorizedAccessException || (error is IOException && (error.HResult & 0xFFFF) is 5 or 32)))
            {
                Thread.Sleep(15);
            }
        }
    }
}
