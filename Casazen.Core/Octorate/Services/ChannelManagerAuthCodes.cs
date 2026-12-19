namespace Casazen.Core.Octorate.Services;

public static class ChannelManagerAuthCodes
{
    public const string Refused = "cm_auth_failed";

    // The migration RenameChannelManagerAuthCode rewrites the stored code, but an instance still running the previous version during a deploy
    // can write it again: it is read as the same refusal and answered with the new one.
    public const string LegacyRefused = "octorate_auth_failed";

    public static string? Normalize(string? code) => code == LegacyRefused ? Refused : code;
}
