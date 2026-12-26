namespace TypeWhisper.Core.Models;

/// <summary>The rule for <see cref="Profile.TargetAppProcessName" />, shared by dictation and the profile editor.</summary>
public static class ProfileTargetApp
{
    /// <summary>The longest process name a profile can name.</summary>
    public const int MaxLength = 256;

    /// <summary>
    ///     Whether a value is a process name such as discord, without a path. A backtick is refused too: kdotool
    ///     places the search pattern in a JavaScript template literal.
    /// </summary>
    public static bool IsValid(string? value)
    {
        var name = value?.Trim();
        return !string.IsNullOrEmpty(name)
               && name.Length <= MaxLength
               && !name.Any(c => c is '/' or '\\' or ',' or '`' || char.IsControl(c));
    }

    /// <summary>The trimmed app a profile sends its dictation to, or null when it inserts where the dictation started.</summary>
    public static string? Of(Profile? profile)
    {
        return IsValid(profile?.TargetAppProcessName) ? profile!.TargetAppProcessName!.Trim() : null;
    }
}
