using System;
using System.Text.RegularExpressions;

namespace TCAMultiplayer.Updating
{
    public sealed class ReleaseVersion
    {
        public Version Number { get; }
        public string Branch { get; }
        private ReleaseVersion(Version number, string branch) { Number = number; Branch = branch; }
        public override string ToString() => Number.ToString(3) + "-" + Branch;

        public static bool TryParse(string value, out ReleaseVersion version)
        {
            version = null;
            var match = Regex.Match(value ?? "", @"\Av?(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)-([ST])\z");
            if (!match.Success || !Version.TryParse(string.Join(".", match.Groups[1].Value,
                match.Groups[2].Value, match.Groups[3].Value), out var number)) return false;
            version = new ReleaseVersion(number, match.Groups[4].Value);
            return true;
        }
    }
}
