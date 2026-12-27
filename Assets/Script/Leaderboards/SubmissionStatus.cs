namespace YARG.Leaderboards
{
    public enum SubmissionState
    {
        AwaitingConsent,
        Skipped,
        Saving,
        Queued,
        Uploading,
        SignInRequired,
        Retrying,
        Failed,
        Declined,
        Completed
    }

    public readonly struct SubmissionStatus
    {
        public SubmissionState State { get; }
        public SubmissionReceipt Receipt { get; }
        public string Reason { get; }

        public SubmissionStatus(SubmissionState state, SubmissionReceipt receipt = null, string reason = null)
        {
            State = state;
            Receipt = receipt;
            Reason = reason;
        }
    }
}
