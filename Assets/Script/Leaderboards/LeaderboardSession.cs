using System;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace YARG.Leaderboards
{
    public sealed class PlayerAccount
    {
        [JsonRequired] public string AccountId { get; private set; }
        [JsonRequired] public string DisplayName { get; private set; }

        internal void Refresh(PlayerAccount current)
        {
            if (current.AccountId != AccountId || !current.IsValid)
            {
                throw new InvalidDataException("Unexpected leaderboard account.");
            }
            DisplayName = current.DisplayName;
        }

        internal bool IsValid => !string.IsNullOrWhiteSpace(AccountId) && !string.IsNullOrWhiteSpace(DisplayName);
    }

    internal sealed class SignInResponse
    {
        [JsonRequired] public string Token { get; set; }
        [JsonRequired] public DateTimeOffset ExpiresAt { get; set; }
        [JsonRequired] public PlayerAccount Account { get; set; }
    }

    public sealed class LeaderboardSession
    {
        public Uri Provider { get; }
        public PlayerAccount Account { get; }
        public DateTimeOffset ExpiresAt { get; }
        public bool IsExpired => ExpiresAt <= DateTimeOffset.UtcNow;
        [JsonIgnore] internal string Token { get; }

        internal void ValidateFor(Uri provider)
        {
            if (Provider != provider)
            {
                throw new ArgumentException("The session does not belong to this provider.");
            }
            if (IsExpired)
            {
                throw new ProviderException(HttpStatusCode.Unauthorized, "session_expired", false);
            }
        }

        internal LeaderboardSession(Uri provider, PlayerAccount account, DateTimeOffset expiresAt, string token)
        {
            Provider = provider;
            Account = account;
            ExpiresAt = expiresAt;
            Token = token;
            if (!account.IsValid || IsExpired || !Regex.IsMatch(token, @"\A[A-Za-z0-9._~+/-]+=*\z"))
            {
                throw new InvalidDataException("Invalid leaderboard session.");
            }
        }
    }
}
