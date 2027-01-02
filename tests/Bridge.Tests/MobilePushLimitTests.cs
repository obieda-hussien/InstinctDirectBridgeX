using Bridge.Mcp.Public;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The two caps on what the phone can push at the bridge: 25 instructions waiting, and 1 GiB in the inbox on top of the
/// 64 MiB per file that was already there.
///
/// Both numbers and both sentences are the owner's - he chose them and approved the wording - so what is tested here is
/// that they hold at their boundary and that a refusal is a sentence rather than a silent drop. The instruction cap is
/// also driven on a real page by the windows end-to-end run; this file proves the arithmetic underneath it.
/// </summary>
public sealed class MobilePushLimitTests
{
    private const long Gib = 1024L * 1024 * 1024;

    [Fact]
    public void The_inbox_takes_a_file_that_fills_it_exactly_and_refuses_one_byte_more()
    {
        // The boundary is the whole point: a cap that refuses a byte short is a cap nobody can reach, and a cap that
        // allows a byte over is not a cap.
        Assert.Null(MobilePage.InboxRefusal(Gib - 10, 10, Gib));
        Assert.Equal(MobilePage.MobileInboxFullSentence, MobilePage.InboxRefusal(Gib - 10, 11, Gib));

        // An empty inbox still refuses a file larger than the whole cap rather than accepting it and failing later.
        Assert.Equal(MobilePage.MobileInboxFullSentence, MobilePage.InboxRefusal(0, Gib + 1, Gib));
        Assert.Null(MobilePage.InboxRefusal(0, Gib, Gib));

        // A full inbox refuses the smallest file.
        Assert.Equal(MobilePage.MobileInboxFullSentence, MobilePage.InboxRefusal(Gib, 1, Gib));
    }

    [Fact]
    public void The_numbers_are_the_ones_the_owner_chose()
    {
        // Not decoration: these are the values that went to him as a choice, and a quiet change to either is a change to
        // what he agreed to. 64 MiB per file is unchanged from before.
        Assert.Equal(64L * 1024 * 1024, MobilePage.MobileUploadMaxBytes);
        Assert.Equal(Gib, MobilePage.MobileInboxMaxBytes);
        // The instruction cap's number and its sentence live in the core, which owns the queue, and are pinned there by
        // the queue's own test: a copy here would be a second place for the wording to drift.
    }
}
