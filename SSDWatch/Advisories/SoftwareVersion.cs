using System.Text.RegularExpressions;

namespace SSDWatch.Advisories
{
    /// <summary>
    /// A dotted numeric version with any number of parts ("621.14", "26.10.2", "32.0.16.2114").
    /// Missing trailing parts are treated as zero when comparing, so "1.2" == "1.2.0.0".
    /// Pre-release suffixes ("-beta") are kept for display but ignored when comparing.
    /// </summary>
    public sealed class SoftwareVersion : IComparable<SoftwareVersion>, IEquatable<SoftwareVersion>
    {
        private static readonly Regex VersionRegex = new(@"\d+(?:\.\d+)*", RegexOptions.Compiled);

        public IReadOnlyList<int> Parts { get; }
        public string? PreRelease { get; }

        public int Major => Part(0);
        public int Minor => Part(1);
        public int Patch => Part(2);
        public int Revision => Part(3);

        public SoftwareVersion(IEnumerable<int> parts, string? preRelease = null)
        {
            var list = parts.ToArray();
            if (list.Length == 0)
                throw new ArgumentException("A version needs at least one part.", nameof(parts));
            Parts = list;
            PreRelease = string.IsNullOrWhiteSpace(preRelease) ? null : preRelease;
        }

        public int Part(int index) => index < Parts.Count ? Parts[index] : 0;

        /// <summary>
        /// Parses the first dotted number found in the text. Accepts "v1.2", "Version 1.2.3 (build 5)",
        /// "3.1.0-beta" and similar. Returns false if no digits are present.
        /// </summary>
        public static bool TryParse(string? raw, out SoftwareVersion version)
        {
            version = null!;
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            var match = VersionRegex.Match(raw);
            if (!match.Success)
                return false;

            var parts = new List<int>();
            foreach (string piece in match.Value.Split('.'))
            {
                // Overflowing segments (e.g. build timestamps) are clamped rather than rejected.
                parts.Add(int.TryParse(piece, out int n) ? n : int.MaxValue);
            }

            string? pre = null;
            int end = match.Index + match.Length;
            if (end < raw.Length && raw[end] == '-')
            {
                var tail = Regex.Match(raw[(end + 1)..], @"^[0-9A-Za-z.]+");
                if (tail.Success)
                    pre = tail.Value;
            }

            version = new SoftwareVersion(parts, pre);
            return true;
        }

        public int CompareTo(SoftwareVersion? other)
        {
            if (other is null) return 1;
            int len = Math.Max(Parts.Count, other.Parts.Count);
            for (int i = 0; i < len; i++)
            {
                int c = Part(i).CompareTo(other.Part(i));
                if (c != 0) return c;
            }
            return 0;
        }

        public bool Equals(SoftwareVersion? other) => other is not null && CompareTo(other) == 0;
        public override bool Equals(object? obj) => obj is SoftwareVersion v && Equals(v);

        public override int GetHashCode()
        {
            // Trailing zeros must not affect the hash, to stay consistent with Equals.
            int last = Parts.Count - 1;
            while (last > 0 && Parts[last] == 0) last--;
            var hc = new HashCode();
            for (int i = 0; i <= last; i++) hc.Add(Parts[i]);
            return hc.ToHashCode();
        }

        public override string ToString()
        {
            string core = string.Join('.', Parts);
            return PreRelease == null ? core : $"{core}-{PreRelease}";
        }

        /// <summary>
        /// Convenience wrapper: does <paramref name="actualVersionRaw"/> satisfy <paramref name="expression"/>?
        /// An empty expression matches everything. An unparseable version or an invalid expression never matches.
        /// </summary>
        public static bool MatchesExpression(string? actualVersionRaw, string? expression)
        {
            if (string.IsNullOrWhiteSpace(expression))
                return true;
            if (!TryParse(actualVersionRaw, out var actual))
                return false;
            return VersionRange.TryParse(expression, out var range, out _) && range.Matches(actual);
        }
    }

    /// <summary>
    /// A parsed version-range expression.
    /// <list type="bullet">
    /// <item>Comparators: <c>&gt;= &gt; &lt;= &lt; == = !=</c>; a bare version means "equals".</item>
    /// <item>AND: <c>&amp;&amp;</c> or just whitespace — <c>&gt;=1.0 &lt;2.0</c>.</item>
    /// <item>OR: <c>||</c> (a comma is accepted too, for older rule files).</item>
    /// <item>Wildcards: <c>26.*</c> or <c>26.1.x</c> match anything with that prefix.</item>
    /// <item>Inclusive span: <c>1.0 - 1.4.1</c>.</item>
    /// </list>
    /// </summary>
    public sealed class VersionRange
    {
        private readonly List<List<Func<SoftwareVersion, bool>>> _orGroups = new();

        public string Expression { get; }

        private VersionRange(string expression) => Expression = expression;

        public bool Matches(SoftwareVersion version) =>
            _orGroups.Any(group => group.All(test => test(version)));

        private static readonly Regex Comparator = new(
            @"\G\s*(?<op>>=|<=|==|!=|>|<|=)?\s*v?(?<ver>\d+(?:\.(?:\d+|[xX*]))*)(?:-[0-9A-Za-z.]+)?(?:\s*(?:&&|\s)\s*|\s*$)",
            RegexOptions.Compiled);

        private static readonly Regex HyphenRange = new(
            @"^\s*v?(?<lo>\d+(?:\.\d+)*)\s+-\s+v?(?<hi>\d+(?:\.\d+)*)\s*$",
            RegexOptions.Compiled);

        public static bool TryParse(string? expression, out VersionRange range, out string error)
        {
            range = new VersionRange(expression ?? string.Empty);
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(expression))
                return true;

            var groups = expression.Split(new[] { "||", "," }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (groups.Length == 0)
            {
                error = "The version range is empty.";
                return false;
            }

            foreach (string group in groups)
            {
                var tests = new List<Func<SoftwareVersion, bool>>();

                var hyphen = HyphenRange.Match(group);
                if (hyphen.Success)
                {
                    SoftwareVersion.TryParse(hyphen.Groups["lo"].Value, out var lo);
                    SoftwareVersion.TryParse(hyphen.Groups["hi"].Value, out var hi);
                    tests.Add(v => v.CompareTo(lo) >= 0 && v.CompareTo(hi) <= 0);
                }
                else
                {
                    int pos = 0;
                    while (pos < group.Length)
                    {
                        var m = Comparator.Match(group, pos);
                        if (!m.Success || m.Length == 0)
                        {
                            error = $"Cannot understand '{group[pos..].Trim()}' in version range '{expression}'. " +
                                    "Use e.g. \">=1.0 && <2.0\", \"26.*\" or \"1.0 - 1.4.1\".";
                            return false;
                        }

                        tests.Add(BuildTest(m.Groups["op"].Value, m.Groups["ver"].Value));
                        pos += m.Length;
                    }
                }

                if (tests.Count == 0)
                {
                    error = $"The version range '{expression}' has an empty clause.";
                    return false;
                }

                range._orGroups.Add(tests);
            }

            return true;
        }

        private static Func<SoftwareVersion, bool> BuildTest(string op, string verText)
        {
            string[] pieces = verText.Split('.');
            bool wildcard = pieces[^1] is "x" or "X" or "*";

            if (wildcard)
            {
                // "26.*" => prefix match on the numeric parts that precede the wildcard.
                var prefix = pieces[..^1].Select(p => int.TryParse(p, out int n) ? n : int.MaxValue).ToArray();
                bool negate = op == "!=";
                return v =>
                {
                    bool match = true;
                    for (int i = 0; i < prefix.Length && match; i++)
                        match = v.Part(i) == prefix[i];
                    return negate ? !match : match;
                };
            }

            SoftwareVersion.TryParse(verText, out var target);
            return op switch
            {
                ">=" => v => v.CompareTo(target) >= 0,
                "<=" => v => v.CompareTo(target) <= 0,
                ">" => v => v.CompareTo(target) > 0,
                "<" => v => v.CompareTo(target) < 0,
                "!=" => v => v.CompareTo(target) != 0,
                _ => v => v.CompareTo(target) == 0
            };
        }
    }

    /// <summary>
    /// Translates a raw version string as found on the machine into the format a rule's version range is written in.
    /// For example NVIDIA ships the driver version "621.14" on its download page but Windows stores it in files as
    /// "32.0.16.2114". Each check can name a format, so version and range always use the same notation.
    /// </summary>
    public interface IVersionFormat
    {
        string Name { get; }
        bool TryNormalize(string raw, out SoftwareVersion version);
    }

    public static class VersionFormats
    {
        public const string Default = "Default";

        private static readonly Dictionary<string, IVersionFormat> Registry = new(StringComparer.OrdinalIgnoreCase);

        static VersionFormats()
        {
            Register(new DefaultVersionFormat());
            Register(new NvidiaDriverVersionFormat());
        }

        public static void Register(IVersionFormat format) => Registry[format.Name] = format;

        public static IEnumerable<string> Names => Registry.Keys;

        public static bool TryGet(string? name, out IVersionFormat format)
        {
            if (string.IsNullOrWhiteSpace(name))
                name = Default;
            return Registry.TryGetValue(name, out format!);
        }

        private sealed class DefaultVersionFormat : IVersionFormat
        {
            public string Name => Default;
            public bool TryNormalize(string raw, out SoftwareVersion version) => SoftwareVersion.TryParse(raw, out version);
        }

        /// <summary>
        /// Windows file/driver version "32.0.16.2114" -> NVIDIA release "621.14".
        /// Strings that already look like a release ("621.14") pass through unchanged.
        /// </summary>
        private sealed class NvidiaDriverVersionFormat : IVersionFormat
        {
            public string Name => "NvidiaDriver";

            public bool TryNormalize(string raw, out SoftwareVersion version)
            {
                if (!SoftwareVersion.TryParse(raw, out var parsed))
                {
                    version = null!;
                    return false;
                }

                if (parsed.Parts.Count < 4)
                {
                    version = parsed;
                    return true;
                }

                // Last digit of the third part + the fourth part padded to four digits: 6 + 2114 = 62114 => 621.14
                string digits = (parsed.Part(2) % 10).ToString() + parsed.Part(3).ToString("D4");
                string text = $"{digits[..^2]}.{digits[^2..]}";
                return SoftwareVersion.TryParse(text, out version);
            }
        }
    }
}
