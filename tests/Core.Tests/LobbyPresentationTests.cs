using DelayMeasure.Client;
using DelayMeasure.Protocol;
using Xunit;

namespace DelayMeasure.Core.Tests;

public sealed class LobbyPresentationTests
{
    [Fact]
    public void ClockUncertainUsesMedianOfDiagnosticCentersWithoutChangingAcceptance()
    {
        LabOutcome?[] attempts = [Uncertain(367), Uncertain(418), Uncertain(407)];
        var result = LabPresentation.Result(attempts);
        Assert.Equal(new LabResult("Preliminary", 407, 3, 3), result);
        Assert.All(attempts, t =>
        {
            Assert.Null(t!.AcceptedDelay);
            Assert.Equal("NOT ACCEPTED", t.DiagnosticDelay?.Acceptance);
        });
        using var output = new StringWriter();
        LabPresentation.PrintAttempt(output, 1, Uncertain(367));
        LabPresentation.Print(output, result);
        Assert.Contains("~367", output.ToString());
        Assert.Contains("~407", output.ToString());
        Assert.Contains("ПРЕДВАРИТЕЛЬНО", output.ToString());
        Assert.Contains("~116", output.ToString());
    }

    [Fact]
    public void AcceptedSeriesMedianExcludesPreliminaryAndDspRefusals()
    {
        var rejected = new LabOutcome("Rejected", "NotEvaluated", "Rejected");
        var accepted = new LabOutcome("Matched", "Success", null, 20, new(210, 200, 220, "ACCEPTED"));
        Assert.Equal(new LabResult("Accepted", 210, 3, 2), LabPresentation.Result([accepted, rejected, Uncertain(407)]));
        Assert.Equal(new LabResult("Unknown", null, 1, 0), LabPresentation.Result([rejected]));
    }

    [Fact]
    public void ReceiverSelectionIsAutomaticOnlyForSingleEntry()
    {
        var first = new LobbyReceiver(Guid.NewGuid(), "Home PC");
        var second = new LobbyReceiver(Guid.NewGuid(), "Laptop");
        Assert.Null(Menu.Choose([], () => throw new InvalidOperationException()));
        Assert.Equal(first, Menu.Choose([first], () => throw new InvalidOperationException()));
        Assert.Equal(second, Menu.Choose([first, second], () => 2));
        Assert.Null(Menu.Choose([first, second], () => 0));
    }

    [Fact]
    public void ConsentUsesCharactersSoRussianDenialCannotBecomeEnglishApproval()
    {
        Assert.True(Menu.ConsentAnswer('Y'));
        Assert.True(Menu.ConsentAnswer('Д'));
        Assert.False(Menu.ConsentAnswer('N'));
        Assert.False(Menu.ConsentAnswer('Н'));
        Assert.Null(Menu.ConsentAnswer('\r'));
    }

    private static LabOutcome Uncertain(decimal center) => new("Matched", "ClockUncertain", "ClockWidth", 116,
        DiagnosticDelay: new(center, center - 58, center + 58, "NOT ACCEPTED"));
}
