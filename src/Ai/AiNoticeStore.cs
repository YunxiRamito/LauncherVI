using System.Globalization;

namespace LauncherVI.Ai;

// Acknowledgement belongs to the launcher account, independent of provider settings and chat history.
internal sealed class AiNoticeStore(string directory)
{
    private string Marker(long uid) => Path.Combine(directory, uid.ToString(CultureInfo.InvariantCulture) + ".accepted");

    internal bool HasAccepted(long? uid) => uid is > 0 && File.Exists(Marker(uid.Value));

    internal bool TryAccept(long uid)
    {
        if (uid <= 0) return false;
        try
        {
            Directory.CreateDirectory(directory);
            using var marker = File.Open(Marker(uid), FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
