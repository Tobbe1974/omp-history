using System.Text.RegularExpressions;
using OmpHistory.Models;

namespace OmpHistory.Services;

public static partial class ContradictionDetector
{
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "that", "this", "from", "into", "when", "where", "which",
        "are", "was", "were", "will", "would", "should", "must", "never", "always", "only",
        "not", "dont", "don't", "cannot", "can", "may", "might", "use", "using", "used",
        "have", "has", "had", "been", "being", "their", "there", "they", "them", "then",
        "than", "also", "more", "some", "such", "each", "any", "all", "both", "other",
        "your", "our", "you", "its", "it", "is", "in", "on", "at", "to", "of", "or", "by", "as", "an", "a",
        "file", "files", "code", "keep", "make", "add", "run", "running", "before", "after"
    };

    private static readonly string[] NegativeMarkers =
    [
        "never ", "do not ", "don't ", "must not ", "mustn't ", "should not ", "shouldn't ",
        "cannot ", "can't ", "avoid ", "forbid", "prohibit", "without ", "no ", "none "
    ];

    private static readonly string[] PositiveMarkers =
    [
        "always ", "must ", "should ", "required", "include ", "prefer ", "use ", "keep ", "assign ", "run "
    ];

    [GeneratedRegex(@"[a-zA-Z0-9_`./-]+")]
    private static partial Regex TokenRegex();

    public static IReadOnlyList<string> ExtractStatements(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return [];
        }

        var results = new List<string>();
        var inCodeBlock = false;
        var lines = markdown.Split(['\r', '\n']);

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                inCodeBlock = !inCodeBlock;
                continue;
            }
            if (inCodeBlock || string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }
            if (trimmed.StartsWith('#') || trimmed.StartsWith('|') || trimmed.StartsWith("---", StringComparison.Ordinal))
            {
                continue;
            }

            // Strip bullet or numbered list prefix
            var cleaned = Regex.Replace(trimmed, @"^(?:[-*+]\s+|\d+[.)]\s+)", "").Trim();
            if (cleaned.Length < 12)
            {
                continue;
            }

            results.Add(cleaned);
        }

        return results;
    }

    public static IReadOnlyList<ContradictionItem> DetectContradictions(
        IReadOnlyList<PersonalDocRecord> personalDocs,
        IReadOnlyList<(string SourceLabel, string Content)> agentsDocs,
        IReadOnlyList<PersonalDocResolutionRecord> resolutions)
    {
        var contradictions = new List<ContradictionItem>();
        var seenPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var agentsStatements = new List<(string SourceLabel, string Statement, HashSet<string> Keywords, bool IsNeg, bool IsPos)>();
        foreach (var (sourceLabel, content) in agentsDocs)
        {
            foreach (var stmt in ExtractStatements(content))
            {
                var kw = ExtractKeywords(stmt);
                if (kw.Count == 0) continue;
                var (isNeg, isPos) = ClassifyPolarity(stmt);
                agentsStatements.Add((sourceLabel, stmt, kw, isNeg, isPos));
            }
        }

        foreach (var doc in personalDocs.Where(d => d.IsEnabled))
        {
            var personalStatements = ExtractStatements(doc.Content);
            foreach (var pStmt in personalStatements)
            {
                var pKw = ExtractKeywords(pStmt);
                if (pKw.Count == 0) continue;
                var (pNeg, pPos) = ClassifyPolarity(pStmt);

                foreach (var aItem in agentsStatements)
                {
                    if (string.Equals(pStmt, aItem.Statement, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var shared = pKw.Intersect(aItem.Keywords, StringComparer.OrdinalIgnoreCase).ToList();
                    if (shared.Count < 2)
                    {
                        continue;
                    }

                    // Contradiction when one statement has negative directive polarity ("never", "do not", etc.)
                    // and the other has positive/affirmative polarity on the same topic keywords,
                    // OR both share strong subject tokens (>= 3) with opposing directives/values.
                    var polarityConflict = (pNeg && !aItem.IsNeg && aItem.IsPos) || (!pNeg && pPos && aItem.IsNeg);
                    var valueConflict = shared.Count >= 3 && (pNeg != aItem.IsNeg || HasConflictingValues(pStmt, aItem.Statement));

                    if (!polarityConflict && !valueConflict)
                    {
                        continue;
                    }

                    var pairKey = $"{doc.Id}||{pStmt}||{aItem.Statement}";
                    if (!seenPairs.Add(pairKey))
                    {
                        continue;
                    }

                    var resolution = resolutions.FirstOrDefault(r =>
                        r.DocId == doc.Id &&
                        string.Equals(r.PersonalStatement.Trim(), pStmt.Trim(), StringComparison.OrdinalIgnoreCase) &&
                        (string.IsNullOrEmpty(r.AgentsStatement) ||
                         string.Equals(r.AgentsStatement.Trim(), aItem.Statement.Trim(), StringComparison.OrdinalIgnoreCase)));

                    var warningMessage = $"In omp-history {doc.Name} this \"{pStmt}\" contradicts \"{aItem.Statement}\" within {aItem.SourceLabel}";

                    contradictions.Add(new ContradictionItem(
                        DocId: doc.Id,
                        DocName: doc.Name,
                        PersonalStatement: pStmt,
                        AgentsStatement: aItem.Statement,
                        AgentsSource: aItem.SourceLabel,
                        WarningMessage: warningMessage,
                        SharedKeywords: shared,
                        ResolutionId: resolution?.Id,
                        Winner: resolution?.Winner));
                }
            }
        }

        return contradictions;
    }

    private static HashSet<string> ExtractKeywords(string statement)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in TokenRegex().Matches(statement))
        {
            var token = match.Value.Trim('`', '.', '/', '-', '_').ToLowerInvariant();
            if (token.Length < 3 || StopWords.Contains(token))
            {
                continue;
            }
            set.Add(token);
        }
        return set;
    }

    private static (bool IsNegative, bool IsPositive) ClassifyPolarity(string statement)
    {
        var lower = " " + statement.ToLowerInvariant() + " ";
        var isNeg = NegativeMarkers.Any(m => lower.Contains(m, StringComparison.Ordinal));
        var isPos = PositiveMarkers.Any(m => lower.Contains(m, StringComparison.Ordinal)) || !isNeg;
        return (isNeg, isPos);
    }

    private static bool HasConflictingValues(string stmtA, string stmtB)
    {
        // Check if both statements contain backticked or quoted identifiers that differ while talking about the same subject
        var backticksA = Regex.Matches(stmtA, @"`([^`]+)`").Select(m => m.Groups[1].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var backticksB = Regex.Matches(stmtB, @"`([^`]+)`").Select(m => m.Groups[1].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (backticksA.Count > 0 && backticksB.Count > 0 && !backticksA.SetEquals(backticksB))
        {
            var lowerA = stmtA.ToLowerInvariant();
            var lowerB = stmtB.ToLowerInvariant();
            if ((lowerA.Contains("must") || lowerA.Contains("always") || lowerA.Contains("only") || lowerA.Contains("never")) &&
                (lowerB.Contains("must") || lowerB.Contains("always") || lowerB.Contains("only") || lowerB.Contains("never")))
            {
                return true;
            }
        }
        return false;
    }

    public static IReadOnlyList<(string SourceLabel, string Content)> LoadAgentsMdFiles(string? repoPath)
    {
        var result = new List<(string SourceLabel, string Content)>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddFile(string filePath, string label)
        {
            try
            {
                if (!File.Exists(filePath)) return;
                var full = Path.GetFullPath(filePath);
                if (!seenPaths.Add(full)) return;
                var content = File.ReadAllText(full);
                if (!string.IsNullOrWhiteSpace(content))
                {
                    result.Add((label, content));
                }
            }
            catch
            {
                // ignore unreadable files
            }
        }

        if (!string.IsNullOrWhiteSpace(repoPath) && Directory.Exists(repoPath))
        {
            TryAddFile(Path.Combine(repoPath, "AGENTS.md"), "AGENTS.md");
            TryAddFile(Path.Combine(repoPath, ".omp", "AGENTS.md"), ".omp/AGENTS.md");
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            TryAddFile(Path.Combine(home, ".omp", "agent", "AGENTS.md"), "~/.omp/agent/AGENTS.md");
        }

        return result;
    }
}
