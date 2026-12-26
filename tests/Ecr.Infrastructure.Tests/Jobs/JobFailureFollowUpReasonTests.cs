using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F131: the stored reason of a job whose step failed while the other months went to a new job. The page of jobs says it in the reader's
/// language only when the whole text is one envelope of the catalogue: with words put before the envelope it showed the raw JSON.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
public sealed class JobFailureFollowUpReasonTests
{
    private static readonly JobFailureFollowUp.FollowUp FollowUp = new("{}", 202602, [202603, 202604]);

    /// <summary>The cause is an envelope already: it stays whole inside the one that names the months.</summary>
    [Theory]
    [InlineData("job-7", "jobs.stepFailed.continues")]
    [InlineData(null, "jobs.stepFailed.notQueued")]
    public void The_reason_is_one_envelope_with_the_cause_inside(string? newJob, string key)
    {
        var cause = new JobProgressMessageEnvelope("err.X", new Dictionary<string, string> { ["sheets"] = "A; B" });

        var stored = JobFailureFollowUp.Reason(FollowUp, newJob, JobProgressMessageCodec.Encode(cause));

        Assert.True(JobProgressMessageCodec.TryDecode(stored, out var envelope), stored);
        Assert.Equal(key, envelope.Key);
        Assert.Equal(("202602", "202603,202604"), (envelope.Params!["period"], envelope.Params["periods"]));
        Assert.Equal(newJob, envelope.Params.GetValueOrDefault("job"));
        Assert.Equal("err.X", envelope.Inner!.Key);
        Assert.Equal("A; B", envelope.Inner.Params!["sheets"]);
    }

    /// <summary>A cause without a key is a plain text: it is a value of the envelope.</summary>
    [Fact]
    public void A_plain_cause_is_kept_as_it_is()
    {
        var stored = JobFailureFollowUp.Reason(FollowUp, "job-7", "Timeout (c-1)");

        Assert.True(JobProgressMessageCodec.TryDecode(stored, out var envelope), stored);
        Assert.Equal("Timeout (c-1)", envelope.Params!["message"]);
        Assert.Null(envelope.Inner);
    }

    /// <summary>The column has a limit; a cut envelope would be raw text again, so the text of the cause is what gets shorter.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_long_cause_never_breaks_the_envelope(bool withKey)
    {
        var text = string.Concat(Enumerable.Repeat("\"line\"\n", IJobProgressStore.MaxErrorLength));
        var cause = withKey
            ? JobProgressMessageCodec.Encode(
                new JobProgressMessageEnvelope("err.X", new Dictionary<string, string> { ["list"] = new('x', IJobProgressStore.MaxErrorLength - 40) }))
            : text[..IJobProgressStore.MaxErrorLength];

        var stored = JobFailureFollowUp.Reason(FollowUp, "job-7", cause);

        Assert.True(stored.Length <= IJobProgressStore.MaxErrorLength, $"{stored.Length}");
        Assert.True(JobProgressMessageCodec.TryDecode(stored, out _), stored);
    }
}
