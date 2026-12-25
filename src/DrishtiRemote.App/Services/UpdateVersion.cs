using System.Globalization;

namespace DrishtiRemote.App.Services;

/// <summary>
/// Semantic version used for update checks: major.minor.patch with optional dot-separated
/// prerelease identifiers. Build metadata after '+' is accepted and ignored for ordering.
/// </summary>
public sealed class UpdateVersion : IComparable<UpdateVersion>, IEquatable<UpdateVersion>
{
    private readonly string _preRelease;

    private UpdateVersion(int major, int minor, int patch, string preRelease)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        _preRelease = preRelease;
    }

    public int Major { get; }

    public int Minor { get; }

    public int Patch { get; }

    /// <summary>Prerelease identifiers without the leading '-', empty for stable releases.</summary>
    public string PreRelease => _preRelease;

    public bool IsPrerelease => _preRelease.Length > 0;

    public string Normalized => IsPrerelease ? $"{Major}.{Minor}.{Patch}-{_preRelease}" : $"{Major}.{Minor}.{Patch}";

    /// <summary>Parses tags like "v1.2.3", "1.2.3-preview.2", and "v1.2.3+abc123".</summary>
    public static bool TryParse(string? input, out UpdateVersion version)
    {
        version = null!;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var text = input.Trim();
        if (text.Length is 0 or > 96)
        {
            return false;
        }

        if (text[0] is 'v' or 'V')
        {
            text = text[1..];
        }

        if (text.Length == 0)
        {
            return false;
        }

        var metadataIndex = text.IndexOf('+');
        if (metadataIndex >= 0)
        {
            var metadata = text[(metadataIndex + 1)..];
            if (!IsValidIdentifiers(metadata))
            {
                return false;
            }

            text = text[..metadataIndex];
        }

        var prereleaseIndex = text.IndexOf('-');
        var core = prereleaseIndex >= 0 ? text[..prereleaseIndex] : text;
        var preRelease = prereleaseIndex >= 0 ? text[(prereleaseIndex + 1)..] : string.Empty;
        if (prereleaseIndex >= 0 && !IsValidIdentifiers(preRelease))
        {
            return false;
        }

        var parts = core.Split('.');
        if (parts.Length != 3 ||
            !TryParseNumber(parts[0], out var major) ||
            !TryParseNumber(parts[1], out var minor) ||
            !TryParseNumber(parts[2], out var patch))
        {
            return false;
        }

        version = new UpdateVersion(major, minor, patch, preRelease);
        return true;
    }

    public int CompareTo(UpdateVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var result = Major.CompareTo(other.Major);
        if (result != 0)
        {
            return result;
        }

        result = Minor.CompareTo(other.Minor);
        if (result != 0)
        {
            return result;
        }

        result = Patch.CompareTo(other.Patch);
        if (result != 0)
        {
            return result;
        }

        if (!IsPrerelease && !other.IsPrerelease)
        {
            return 0;
        }

        if (!IsPrerelease)
        {
            return 1;
        }

        if (!other.IsPrerelease)
        {
            return -1;
        }

        var left = _preRelease.Split('.');
        var right = other._preRelease.Split('.');
        var count = Math.Min(left.Length, right.Length);
        for (var i = 0; i < count; i++)
        {
            var a = left[i];
            var b = right[i];
            var aNumeric = IsNumeric(a);
            var bNumeric = IsNumeric(b);
            if (aNumeric && bNumeric)
            {
                // Compare arbitrary-length numeric identifiers without integer overflow.
                var aTrimmed = a.TrimStart('0');
                var bTrimmed = b.TrimStart('0');
                if (aTrimmed.Length == 0)
                {
                    aTrimmed = "0";
                }

                if (bTrimmed.Length == 0)
                {
                    bTrimmed = "0";
                }

                result = aTrimmed.Length.CompareTo(bTrimmed.Length);
                if (result != 0)
                {
                    return result;
                }

                result = string.CompareOrdinal(aTrimmed, bTrimmed);
                if (result != 0)
                {
                    return result;
                }
            }
            else if (aNumeric)
            {
                return -1;
            }
            else if (bNumeric)
            {
                return 1;
            }
            else
            {
                result = string.CompareOrdinal(a, b);
                if (result != 0)
                {
                    return result;
                }
            }
        }

        return left.Length.CompareTo(right.Length);
    }

    public bool Equals(UpdateVersion? other) => other is not null && CompareTo(other) == 0;

    public override bool Equals(object? obj) => obj is UpdateVersion other && CompareTo(other) == 0;

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Normalized);

    public override string ToString() => Normalized;

    private static bool TryParseNumber(string value, out int number)
    {
        number = 0;
        if (value.Length == 0)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    private static bool IsValidIdentifiers(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        foreach (var part in value.Split('.'))
        {
            if (part.Length == 0)
            {
                return false;
            }

            foreach (var ch in part)
            {
                if (ch is not ((>= '0' and <= '9') or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '-'))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool IsNumeric(string value)
    {
        foreach (var ch in value)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }
}
