using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace YARG.Leaderboards
{
    public enum SubmissionMode
    {
        Off,
        Ask,
        Automatic
    }

    // The account remains linked when the session expires, including during offline play.
    [JsonObject(MemberSerialization.OptIn)]
    public sealed class LeaderboardLink
    {
        [JsonRequired] public Guid ProfileId { get; private set; }
        [JsonRequired] public Uri Provider { get; private set; }
        [JsonRequired] public PlayerAccount Account { get; private set; }
        [JsonRequired] public DateTimeOffset ExpiresAt { get; private set; }
        [JsonRequired] private Guid SessionId { get; set; }

        // Turning sharing off and back on must not revive a previously queued performance.
        [JsonProperty] private Guid ConsentId { get; set; } = Guid.NewGuid();
        [JsonProperty] private Guid? PublicReplayConsentId { get; set; }

        // Revoking downloads cancels queued public attempts without dropping private scores.
        internal Guid? ConsentFor(bool publishReplay) => publishReplay ? PublicReplayConsentId : ConsentId;
        internal event Action Changed;

        private SubmissionMode _submissions;
        public SubmissionMode Submissions
        {
            get => _submissions;
            set
            {
                if (_submissions != value)
                {
                    bool keepSharing = PublishReplays && value != SubmissionMode.Off;
                    _submissions = value;
                    PublicReplayConsentId = keepSharing ? Guid.NewGuid() : null;
                    ConsentId = Guid.NewGuid();
                    Changed?.Invoke();
                }
            }
        }

        public bool PublishReplays
        {
            get => Submissions != SubmissionMode.Off && PublicReplayConsentId.GetValueOrDefault() != Guid.Empty;
            set
            {
                if (PublishReplays == value || Submissions == SubmissionMode.Off)
                {
                    return;
                }
                PublicReplayConsentId = value ? Guid.NewGuid() : null;
                if (!value)
                {
                    Changed?.Invoke();
                }
            }
        }

        internal void RenewConsent(LeaderboardLink previous)
        {
            _submissions = previous.Submissions;
            PublicReplayConsentId = previous.PublicReplayConsentId;
            ConsentId = previous.ConsentId;
        }

        // Only an explicit named choice grants permission. Never coerce a number into consent.
        [JsonProperty("Submissions")]
        private string SavedSubmissions
        {
            get => Submissions.ToString();
            set => _submissions = value switch
            {
                nameof(SubmissionMode.Ask) => SubmissionMode.Ask,
                nameof(SubmissionMode.Automatic) => SubmissionMode.Automatic,
                _ => SubmissionMode.Off
            };
        }

        private LeaderboardSession _session;
        private bool _credentialUnavailable;

        public bool IsSessionSaved => SessionId != Guid.Empty;
        public bool RequiresSignIn => ExpiresAt <= DateTimeOffset.UtcNow || (_session == null &&
            (!IsSessionSaved || _credentialUnavailable));

        internal bool IsValid => ProfileId != Guid.Empty && Provider.IsAbsoluteUri &&
            LeaderboardSettings.ParseAddress(Provider.AbsoluteUri) == Provider && Account.IsValid;

        [JsonConstructor]
        private LeaderboardLink() { }

        internal LeaderboardLink(Guid profileId, LeaderboardSession session)
        {
            ProfileId = profileId;
            Provider = session.Provider;
            Account = session.Account;
            ExpiresAt = session.ExpiresAt;
            _session = session;
        }

        // Changing the destination or identity in settings must never redirect a saved credential.
        private string Key(Guid id)
        {
            using var hash = SHA256.Create();
            var bytes = Encoding.UTF8.GetBytes($"{id:N}:{ProfileId:N}:{Provider.AbsoluteUri}\n{Account.AccountId}");
            return "YARG-" + BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "");
        }

        internal async Task SaveAsync(ITokenStore store)
        {
            var id = Guid.NewGuid();
            if (await store.WriteAsync(Key(id), _session.Token))
            {
                SessionId = id;
            }
        }

        internal async Task<LeaderboardSession> RestoreAsync(ITokenStore store)
        {
            var id = SessionId;
            if (ExpiresAt <= DateTimeOffset.UtcNow)
            {
                ForgetSession(store);
                return null;
            }
            if (_session == null && IsSessionSaved)
            {
                var token = await store.ReadAsync(Key(id));
                if (id != SessionId)
                {
                    return null;
                }

                // A locked store can become available again. Keep the handle and retry on the next request.
                _credentialUnavailable = token == null;
                if (token != null)
                {
                    try
                    {
                        _session = new LeaderboardSession(Provider, Account, ExpiresAt, token);
                    }
                    catch (InvalidDataException)
                    {
                        ForgetSession(store);
                    }
                }
            }
            return _session;
        }

        internal void ForgetSession(ITokenStore store)
        {
            _session = null;
            Changed?.Invoke();
            if (IsSessionSaved)
            {
                var id = SessionId;
                SessionId = Guid.Empty;
                _ = store.DeleteAsync(Key(id));
            }
        }
    }
}
