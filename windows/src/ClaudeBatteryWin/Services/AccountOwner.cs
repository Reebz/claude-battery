using ClaudeBatteryWin.Models;

namespace ClaudeBatteryWin.Services;

/// <summary>Whether a stored entry belongs to a given person.</summary>
public enum OwnerMatch
{
    Same,
    Other,

    /// Nothing to compare: the entry is labelled "Account N", or nobody was named.
    Unknown,
}

/// <summary>
/// The one rule for "is this entry that person's?". A stored entry is one person in one organization.
/// Everybody in an organization shares its id, so matching on the id alone made a second person's
/// sign-in overwrite the first person's entry (issue #64).
///
/// A person is the address <c>GET /api/account</c> gave for them, compared without case. Null means
/// nobody was named. An organization's own address never counts, because its members share that too.
/// </summary>
public static class AccountOwner
{
    /// <summary>The person an entry is labelled with, or null when the label is "Account N".</summary>
    public static string? PersonOn(Account entry) =>
        AuthManager.IsPlaceholderEmail(entry.Email) ? null : entry.Email.Trim();

    public static OwnerMatch Compare(Account entry, string? person) =>
        PersonOn(entry) is not { } owner || person is null ? OwnerMatch.Unknown
        : string.Equals(owner, person, StringComparison.OrdinalIgnoreCase) ? OwnerMatch.Same
        : OwnerMatch.Other;

    /// <summary>
    /// The entry a person has in one organization, or null when signing in there adds one. An unnamed
    /// entry is returned only when the person has none of their own.
    ///
    /// When nobody is named, the organization's only entry is the one that can be meant. With several
    /// there is no safe answer, so <paramref name="cannotChoose"/> is set and nothing may be written.
    ///
    /// This only says which entry is meant. Unless both sides are named, whether its session may be
    /// replaced is a question for claude.ai (<see cref="IClaudeApi.GetStoredSessionOwnerAsync"/>).
    /// </summary>
    public static Account? FindEntry(
        IReadOnlyList<Account> entries, string organizationId, string? person, out bool cannotChoose)
    {
        var stored = entries.Where(a => a.OrganizationId == organizationId).ToList();
        cannotChoose = person is null && stored.Count > 1;
        return cannotChoose
            ? null
            : stored.FirstOrDefault(a => Compare(a, person) == OwnerMatch.Same)
                ?? stored.FirstOrDefault(a => Compare(a, person) == OwnerMatch.Unknown);
    }

    /// <summary>
    /// Whether writing this address on the entries that hold a session would put the session on another entry
    /// of that person, whose own session nobody has answered about. An earlier beta could leave somebody
    /// else's there (issue #64), and it would be lost.
    /// </summary>
    /// <param name="isUnanswered">Whether claude.ai has not said yet whose this session is.</param>
    public static bool TakesOverAnUncheckedEntry(
        IReadOnlyList<Account> entries, string sessionKey, string email, Func<string, bool> isUnanswered) =>
        entries.Any(own => own.SessionKey != sessionKey
            && isUnanswered(own.SessionKey)
            && Compare(own, email) == OwnerMatch.Same
            && entries.Any(a => a.SessionKey == sessionKey && a.OrganizationId == own.OrganizationId));

    /// <summary>
    /// The organizations to mark as already added for this person. One that only somebody else is
    /// stored in is not among them.
    /// </summary>
    public static IReadOnlyList<string> OrganizationsStoredFor(IReadOnlyList<Account> entries, string? person) =>
        entries.Where(a => Compare(a, person) != OwnerMatch.Other).Select(a => a.OrganizationId).ToList();
}
