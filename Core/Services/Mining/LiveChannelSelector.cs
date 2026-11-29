using System.Linq;
using Core.Helpers;
using Core.Logging;
using Core.Models;

namespace Core.Services.Mining
{
    /// <summary>
    /// Picks the best eligible live login from a campaign's connect URLs.
    /// </summary>
    public static class LiveChannelSelector
    {
        /// <summary>
        /// Tries the preferred login first, then remaining campaign logins, returning the first eligible match.
        /// </summary>
        public static async Task<string?> SelectBestLiveLoginAsync(
            DropsCampaign campaign,
            string? preferredLogin,
            Func<string, CancellationToken, Task<LiveChannelSnapshot?>> getChannelAsync,
            string logScope,
            CancellationToken ct = default)
        {
            IReadOnlyList<string> logins = EligibleStreamerParser.ParseChannelLogins(campaign);

            if (logins.Count == 0)
            {
                AppLogger.Warn(logScope, $"No channel logins for campaign '{campaign.Name}'. General drops need directory discovery.");
                return null;
            }

            if (!string.IsNullOrWhiteSpace(preferredLogin))
            {
                bool preferredIsCampaignChannel = logins.Any(l => string.Equals(l, preferredLogin, StringComparison.OrdinalIgnoreCase));
                if (!preferredIsCampaignChannel)
                {
                    // The remembered streamer is keyed by category slug, not campaign id, so it can carry over
                    // from an unrelated campaign in the same category. Only honor it if it's actually one of
                    // THIS campaign's own channels - otherwise we'd mine a stream Kick never credits for this drop.
                    AppLogger.Debug(logScope, $"Preferred login '{preferredLogin}' is not one of '{campaign.Name}''s own channels [{string.Join(", ", logins)}] - ignoring.");
                }
                else
                {
                    LiveChannelSnapshot? preferredSnapshot = await getChannelAsync(preferredLogin, ct);
                    if (LiveChannelEligibility.IsEligible(preferredSnapshot, campaign.Slug))
                    {
                        AppLogger.Debug(logScope, $"Selected preferred login '{preferredLogin}' for '{campaign.Name}' (live, category ok, campaign channel confirmed).");
                        return preferredLogin;
                    }

                    AppLogger.Debug(logScope, $"Preferred login '{preferredLogin}' is a campaign channel but not currently eligible for '{campaign.Name}'.");
                }
            }

            foreach (string login in logins)
            {
                if (string.Equals(login, preferredLogin, StringComparison.OrdinalIgnoreCase))
                    continue;

                LiveChannelSnapshot? snapshot = await getChannelAsync(login, ct);
                if (LiveChannelEligibility.IsEligible(snapshot, campaign.Slug))
                {
                    AppLogger.Debug(logScope, $"Selected login '{login}' for '{campaign.Name}' (live, category ok).");
                    return login;
                }
            }

            AppLogger.Warn(logScope, $"No eligible live streamer found for campaign '{campaign.Name}' among {logins.Count} candidate(s).");
            return null;
        }

        /// <summary>
        /// Orders logins with <paramref name="preferredLogin"/> first (when present among them), followed by the rest in order.
        /// </summary>
        public static IEnumerable<string> BuildOrderedLogins(IReadOnlyList<string> logins, string? preferredLogin)
        {
            if (string.IsNullOrWhiteSpace(preferredLogin))
                return logins;

            // The preferred login must be one of the directory logins: a remembered streamer that has dropped out of the
            // directory (e.g. Kick stopped listing them as drops-enabled) is still live in the right category, yet earns no
            // drop progress. Prepending it unconditionally kept the miner on such a streamer indefinitely.
            string? match = logins.FirstOrDefault(l => string.Equals(l, preferredLogin, StringComparison.OrdinalIgnoreCase));
            if (match == null)
                return logins;

            return new[] { match }
                .Concat(logins.Where(l => !string.Equals(l, preferredLogin, StringComparison.OrdinalIgnoreCase)));
        }
    }
}