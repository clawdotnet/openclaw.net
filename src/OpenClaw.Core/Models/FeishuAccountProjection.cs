namespace OpenClaw.Core.Models;

/// <summary>
/// Projects root Feishu config + <c>Accounts[key]</c> into a single-account
/// <see cref="FeishuChannelConfig"/> for <c>FeishuClient</c>.
/// </summary>
public static class FeishuAccountProjection
{
    /// <summary>
    /// Account ids to start: keys of <c>Accounts</c>, or only <c>default</c> when the map is empty.
    /// Keys are trimmed; whitespace-only keys are ignored; trimmed-key collisions throw.
    /// </summary>
    public static IReadOnlyList<string> ListAccountIds(FeishuChannelConfig root)
    {
        ArgumentNullException.ThrowIfNull(root);

        if (root.Accounts is null)
            throw new InvalidOperationException("Feishu Accounts must be an object.");
        if (root.AllowedFromUserIds is null || root.AllowedGroupIds is null)
            throw new InvalidOperationException("Feishu allowlists must be arrays.");
        if (root.Accounts.Count == 0)
            return [FeishuAccountCredentialRefs.DefaultAccountId];

        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (raw, entry) in root.Accounts)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var key = raw.Trim();
            if (!seen.Add(key))
            {
                throw new InvalidOperationException(
                    $"Duplicate Feishu Accounts key after trim: '{key}'.");
            }

            if (entry is not null && entry.Accounts is not { Count: 0 })
                throw new InvalidOperationException($"Feishu account '{key}' must not contain a nested Accounts map.");
            if (entry is not null && (entry.AllowedFromUserIds is null || entry.AllowedGroupIds is null))
                throw new InvalidOperationException($"Feishu account '{key}' allowlists must be arrays.");

            ids.Add(key);
        }

        return ids.Count > 0 ? ids : [FeishuAccountCredentialRefs.DefaultAccountId];
    }

    /// <summary>
    /// Inbound session id for Gateway. <c>default</c> (and blank) leave
    /// <c>null</c> so history stays <c>feishu:{peer}</c>; named accounts use
    /// <c>feishu:{accountId}:{peer}</c> with a canonical account key (group = chat id, DM = open id).
    /// </summary>
    public static string? ResolveInboundSessionId(
        string accountId,
        bool isGroup,
        string? groupId,
        string senderId)
    {
        var peer = isGroup && !string.IsNullOrWhiteSpace(groupId) ? groupId.Trim() : senderId.Trim();
        if (string.IsNullOrWhiteSpace(peer))
            return null;

        if (FeishuAccountCredentialRefs.IsDefaultAccount(accountId))
            return null;

        return string.Concat("feishu:", Uri.EscapeDataString(accountId.Trim().ToLowerInvariant()), ":", peer);
    }

    /// <summary>
    /// When an admin patch omits <c>Accounts</c> or sends an empty map, copy the existing
    /// map so a sparse web form save cannot wipe named bots.
    /// </summary>
    public static void PreserveAccountsWhenPatchEmpty(
        FeishuChannelConfig patch,
        FeishuChannelConfig? existing)
    {
        ArgumentNullException.ThrowIfNull(patch);
        if (patch.Accounts is not { Count: 0 } || existing?.Accounts is not { Count: > 0 })
            return;

        patch.Accounts = new Dictionary<string, FeishuChannelConfig>(
            existing.Accounts,
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Outbound account id: message value, else <c>default</c> if present,
    /// else first map key, else <c>default</c>.
    /// </summary>
    public static string ResolveOutboundAccountId(FeishuChannelConfig root, string? messageAccountId)
    {
        ArgumentNullException.ThrowIfNull(root);

        if (!string.IsNullOrWhiteSpace(messageAccountId))
            return messageAccountId.Trim();

        var ids = ListAccountIds(root);
        var defaultId = FeishuAccountCredentialRefs.DefaultAccountId;
        if (ids.Any(id => string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase)))
            return defaultId;

        return ids.Count > 0 ? ids[0] : defaultId;
    }

    /// <summary>
    /// Looks up an Accounts entry by trimmed account id (OrdinalIgnoreCase),
    /// including when the stored key only differs by surrounding whitespace.
    /// </summary>
    public static bool TryGetAccountEntry(
        FeishuChannelConfig root,
        string accountId,
        out FeishuChannelConfig? entry)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);

        var key = accountId.Trim();
        if (root.Accounts.TryGetValue(key, out entry))
            return true;

        foreach (var kv in root.Accounts)
        {
            if (string.IsNullOrWhiteSpace(kv.Key))
                continue;

            if (string.Equals(kv.Key.Trim(), key, StringComparison.OrdinalIgnoreCase))
            {
                entry = kv.Value;
                return true;
            }
        }

        entry = null;
        return false;
    }

    /// <summary>
    /// Projects one account: credentials via <see cref="FeishuAccountCredentialRefs"/>;
    /// policy inherits from root unless the account overrides relative to type defaults
    /// (<c>{}</c> keeps root); result <c>Accounts</c> is always empty.
    /// </summary>
    public static FeishuChannelConfig Project(FeishuChannelConfig root, string accountId)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);

        var key = accountId.Trim();
        var creds = FeishuAccountCredentialRefs.Resolve(root, key);

        if (FeishuAccountCredentialRefs.IsDefaultAccount(key))
        {
            return new FeishuChannelConfig
            {
                Enabled = root.Enabled,
                AppId = creds.AppId,
                AppIdRef = creds.AppIdRef,
                AppSecret = creds.AppSecret,
                AppSecretRef = creds.AppSecretRef,
                GroupPolicy = root.GroupPolicy,
                AllowedFromUserIds = root.AllowedFromUserIds,
                AllowedGroupIds = root.AllowedGroupIds,
                MaxInboundChars = root.MaxInboundChars,
                RequireMentionInGroup = root.RequireMentionInGroup,
                ExposeInboundMediaUrls = root.ExposeInboundMediaUrls,
                TypingIndicator = root.TypingIndicator,
                Accounts = new Dictionary<string, FeishuChannelConfig>(StringComparer.OrdinalIgnoreCase)
            };
        }

        TryGetAccountEntry(root, key, out var entry);
        entry ??= new FeishuChannelConfig();

        // Policy: start from root; account overrides only when not still at type defaults (empty {} keeps root).
        var groupPolicy = IsDefaultGroupPolicy(entry.GroupPolicy) ? root.GroupPolicy : entry.GroupPolicy.Trim();
        var allowedFrom = entry.AllowedFromUserIds.Length > 0 ? entry.AllowedFromUserIds : root.AllowedFromUserIds;
        var allowedGroups = entry.AllowedGroupIds.Length > 0 ? entry.AllowedGroupIds : root.AllowedGroupIds;
        var maxChars = entry.MaxInboundChars != 4096 ? entry.MaxInboundChars : root.MaxInboundChars;
        var requireMention = entry.RequireMentionInGroup || root.RequireMentionInGroup;
        // ExposeInboundMediaUrls / TypingIndicator default to true; only an explicit false on the account overrides.
        var exposeMedia = entry.ExposeInboundMediaUrls ? root.ExposeInboundMediaUrls : false;
        var typingIndicator = entry.TypingIndicator ? root.TypingIndicator : false;

        return new FeishuChannelConfig
        {
            // Empty shells / own credentials / non-default policy (env-backed) stay enabled.
            // Disable by removing the key (Enabled alone is ambiguous with type defaults).
            Enabled = root.Enabled && IsAccountEntryEnabled(entry),
            AppId = creds.AppId,
            AppIdRef = creds.AppIdRef,
            AppSecret = creds.AppSecret,
            AppSecretRef = creds.AppSecretRef,
            GroupPolicy = groupPolicy,
            AllowedFromUserIds = allowedFrom,
            AllowedGroupIds = allowedGroups,
            MaxInboundChars = maxChars,
            RequireMentionInGroup = requireMention,
            ExposeInboundMediaUrls = exposeMedia,
            TypingIndicator = typingIndicator,
            Accounts = new Dictionary<string, FeishuChannelConfig>(StringComparer.OrdinalIgnoreCase)
        };
    }

    private static bool IsDefaultGroupPolicy(string? groupPolicy)
        => string.IsNullOrWhiteSpace(groupPolicy)
           || string.Equals(groupPolicy.Trim(), "open", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Account-map enabled defaults to false (same as the root type). JSON often omits the field.
    /// Treat empty shells, own credentials, or non-default policy as enabled; <c>enabled: true</c> also enables.
    /// Explicit false with credentials cannot be distinguished reliably — remove the key to disable.
    /// </summary>
    private static bool IsAccountEntryEnabled(FeishuChannelConfig entry)
        => entry.Enabled
           || IsAccountEntryShell(entry)
           || HasOwnCredentials(entry)
           || HasNonDefaultPolicy(entry);

    private static bool HasOwnCredentials(FeishuChannelConfig entry)
        => !string.IsNullOrWhiteSpace(entry.AppId)
           || !string.IsNullOrWhiteSpace(entry.AppSecret)
           || !FeishuAccountCredentialRefs.IsRootDefaultAppIdRef(entry.AppIdRef)
           || !FeishuAccountCredentialRefs.IsRootDefaultAppSecretRef(entry.AppSecretRef);

    /// <summary>
    /// Policy fields that differ from type defaults — keeps env-backed policy-only accounts enabled
    /// without changing <see cref="FeishuChannelConfig"/> to nullable presence tracking.
    /// </summary>
    private static bool HasNonDefaultPolicy(FeishuChannelConfig entry)
        => !IsDefaultGroupPolicy(entry.GroupPolicy)
           || entry.AllowedFromUserIds.Length > 0
           || entry.AllowedGroupIds.Length > 0
           || entry.MaxInboundChars != 4096
           || entry.RequireMentionInGroup
           || !entry.ExposeInboundMediaUrls
           || !entry.TypingIndicator;

    private static bool IsAccountEntryShell(FeishuChannelConfig entry)
        => !HasOwnCredentials(entry)
           && !HasNonDefaultPolicy(entry)
           && entry.Accounts.Count == 0;
}
