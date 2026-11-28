namespace OmpHistory.Models;

public sealed record RepoSummary(
    string Repo,
    int SessionCount,
    string LastUpdatedAt,
    string? RepoPath = null);

public sealed record SessionRecord(
    string SessionId,
    string Repo,
    string Name,
    string CreatedAt,
    string UpdatedAt,
    int ConversationCount,
    double? TotalCredits = null,
    double? TotalCostUsd = null,
    long? TotalTokens = null);

public sealed record ConversationRecord(
    long Id,
    string SessionId,
    string Prompt,
    string ResponseMd,
    string CreatedAt,
    string? DiffPatch = null,
    string? GitTreeBefore = null,
    string? GitTreeAfter = null,
    double? CreditsUsed = null,
    double? CostUsd = null,
    long? TotalTokens = null,
    string? Model = null,
    int SuggestionCount = 0,
    string? ThoughtsMd = null,
    bool IsPending = false);
public sealed record IndexedConversation(
    int TurnNumber,
    ConversationRecord Record);

public sealed record CreateSessionRequest(
    string SessionId,
    string Repo,
    string Name,
    string? RepoPath = null);

public sealed record RenameSessionRequest(
    string Name,
    string? Repo = null,
    string? RepoPath = null);

public sealed record CreateConversationRequest(
    string SessionId,
    string Prompt,
    string ResponseMd,
    string? Repo = null,
    string? SessionName = null,
    string? RepoPath = null,
    string? DiffPatch = null,
    string? GitTreeBefore = null,
    string? GitTreeAfter = null,
    double? CreditsUsed = null,
    double? CostUsd = null,
    long? TotalTokens = null,
    string? Model = null,
    CopilotQuotaSnapshot? CopilotQuota = null,
    IReadOnlyList<long>? SuggestionIds = null,
    string? ThoughtsMd = null,
    bool IsPending = false,
    long? ConversationId = null);

public sealed record UpdateConversationRequest(
    string? ResponseMd = null,
    string? ThoughtsMd = null,
    bool? IsPending = null,
    string? DiffPatch = null,
    string? GitTreeBefore = null,
    string? GitTreeAfter = null,
    double? CreditsUsed = null,
    double? CostUsd = null,
    long? TotalTokens = null,
    string? Model = null,
    CopilotQuotaSnapshot? CopilotQuota = null,
    IReadOnlyList<long>? SuggestionIds = null,
    string? Repo = null,
    string? SessionName = null,
    string? RepoPath = null);
public sealed record FeedbackItem(
    string Id,
    string SessionId,
    long? ConversationId,
    string? QuotedText,
    string Comment,
    string FormattedMessage,
    string CreatedAt,
    string? LocationContext = null);

public sealed record CreateFeedbackRequest(
    string Comment,
    string? QuotedText = null,
    long? ConversationId = null,
    string? LocationContext = null);

public sealed record FeedbackDraftItem(
    string Id,
    long? ConversationId,
    int? TurnNumber,
    string? LocationContext,
    string? QuotedText,
    string Comment);

public sealed record CopilotQuotaSnapshot(
    double CreditsUsed,
    double Remaining,
    double Entitlement,
    double PercentRemaining,
    string? ResetDate = null,
    string? Plan = null,
    string? UpdatedAt = null);

public sealed record ActiveSessionHeartbeatRequest(
    string? Repo = null,
    string? Name = null,
    string? RepoPath = null,
    CopilotQuotaSnapshot? CopilotQuota = null);


public sealed record AppSettingsRecord(
    bool AutoSelectNewConversation,
    bool PinLists,
    bool NtfyEnabled,
    string NtfyServerUrl,
    string NtfyTopic,
    bool AskBeforeDeleteSession = true,
    bool AskBeforeDeleteSuggestion = true);

public sealed record SuggestionRecord(
    long Id,
    string Repo,
    string? RepoPath,
    string? SessionId,
    long? ConversationId,
    string Title,
    string HumanSummary,
    string AgentContext,
    string? FilePaths,
    string? Severity,
    string Status,
    string CreatedAt,
    string UpdatedAt);

public sealed record CreateSuggestionRequest(
    string Title,
    string HumanSummary,
    string AgentContext,
    string? Repo = null,
    string? RepoPath = null,
    string? SessionId = null,
    long? ConversationId = null,
    string? FilePaths = null,
    string? Severity = null);

public sealed record SendSuggestionChangeRequest(
    string? TargetSessionId = null);
public sealed record TurnDetailsRecord(
    ConversationRecord Conversation,
    SessionRecord Session,
    int TurnNumber,
    int TotalTurns);
public sealed record GitCommitInfo(
    string Hash,
    string ShortHash,
    string Subject,
    string Author,
    string RelativeDate);

public sealed record GitFileChange(
    string Status,
    string Path,
    int Additions,
    int Deletions);

public sealed record GitRepoOverview(
    bool IsAvailable,
    string? RepoPath,
    string? CurrentBranch,
    string? HeadCommit,
    int UncommittedFileCount,
    IReadOnlyList<string> Branches,
    IReadOnlyList<GitCommitInfo> RecentCommits,
    string? Error = null);

public sealed record GitDiffResult(
    bool IsAvailable,
    string Mode,
    string Title,
    string? RepoPath,
    string RawDiff,
    int TotalAdditions,
    int TotalDeletions,
    IReadOnlyList<GitFileChange> ChangedFiles,
    string? Error = null);

public sealed record PersonalDocRecord(
    long Id,
    string Name,
    string Content,
    bool IsEnabled,
    string CreatedAt,
    string UpdatedAt);

public sealed record CreatePersonalDocRequest(
    string Name,
    string? Content = null,
    bool IsEnabled = true);

public sealed record UpdatePersonalDocRequest(
    string? Name = null,
    string? Content = null,
    bool? IsEnabled = null);

public sealed record PersonalDocResolutionRecord(
    long Id,
    long DocId,
    string Repo,
    string PersonalStatement,
    string AgentsStatement,
    string Winner,
    string UpdatedAt);

public sealed record SavePersonalDocResolutionRequest(
    long DocId,
    string? Repo,
    string PersonalStatement,
    string? AgentsStatement,
    string Winner);

public sealed record ContradictionItem(
    long DocId,
    string DocName,
    string PersonalStatement,
    string AgentsStatement,
    string AgentsSource,
    string WarningMessage,
    IReadOnlyList<string> SharedKeywords,
    long? ResolutionId,
    string? Winner);
