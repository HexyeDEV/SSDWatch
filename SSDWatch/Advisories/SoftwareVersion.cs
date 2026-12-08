using System.Text.RegularExpressions;

namespace SSDWatch.Advisories
{
    public readonly record struct SoftwareVersion(int Major, int Minor, int Patch, int Revision)
        : IComparable<SoftwareVersion>
    {
        public static bool TryParse(string? raw, out SoftwareVersion version)
        {
            version = default;
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            string cleaned = raw.Trim();
            if (cleaned.StartsWith("v", StringComparison.OrdinalIgnoreCase))
                cleaned = cleaned[1..];

            var match = Regex.Match(cleaned, @"^(\d+)(?:\.(\d+))?(?:\.(\d+))?(?:\.(\d+))?");
            if (!match.Success)
                return false;

            int maj = int.Parse(match.Groups[1].Value);
            int min = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 0;
            int pat = match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 0;
            int rev = match.Groups[4].Success ? int.Parse(match.Groups[4].Value) : 0;

            version = new SoftwareVersion(maj, min, pat, rev);
            return true;
        }

        public int CompareTo(SoftwareVersion other)
        {
            int c = Major.CompareTo(other.Major);
            if (c != 0) return c;
            c = Minor.CompareTo(other.Minor);
            if (c != 0) return c;
            c = Patch.CompareTo(other.Patch);
            if (c != 0) return c;
            return Revision.CompareTo(other.Revision);
        }

        public override string ToString() => Revision > 0
            ? $"{Major}.{Minor}.{Patch}.{Revision}"
            : $"{Major}.{Minor}.{Patch}";

        /// <summary>
        /// Evaluates expressions like ">= 1.0.0 && < 1.4.2", "<= 2.1.0", "== 3.0.1", or comma-separated OR clauses.
        /// </summary>
        public static bool MatchesExpression(string? actualVersionRaw, string? expression)
        {
            if (string.IsNullOrWhiteSpace(expression))
                return true;

            if (!TryParse(actualVersionRaw, out var actual))
                return false;

            // Support "||" or "," as OR groups
            var orClauses = expression.Split(new[] { "||", "," }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var orClause in orClauses)
            {
                var andClauses = orClause.Split(new[] { "&&" }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                bool allMatch = true;
                foreach (var clause in andClauses)
                {
                    if (!EvaluateSingleClause(actual, clause))
                    {
                        allMatch = false;
                        break;
                    }
                }
                if (allMatch)
                    return true;
            }

            return false;
        }

        private static bool EvaluateSingleClause(SoftwareVersion actual, string clause)
        {
            string s = clause.Trim();
            string op = "==";
            if (s.StartsWith(">=", StringComparison.Ordinal) || s.StartsWith("<=", StringComparison.Ordinal) ||
                s.StartsWith("==", StringComparison.Ordinal) || s.StartsWith("!=", StringComparison.Ordinal))
            {
                op = s[..2];
                s = s[2..].Trim();
            }
            else if (s.StartsWith('>') || s.StartsWith('<'))
            {
                op = s[..1];
                s = s[1..].Trim();
            }
            else if (s.StartsWith('='))
            {
                op = "==";
                s = s[1..].Trim();
            }

            if (!TryParse(s, out var target))
                return false;

            int cmp = actual.CompareTo(target);
            return op switch
            {
                ">=" => cmp >= 0,
                "<=" => cmp <= 0,
                ">" => cmp > 0,
                "<" => cmp < 0,
                "!=" => cmp != 0,
                _ => cmp == 0
            };
        }
    }
}
