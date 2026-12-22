using Seatwise;

public class RulesTests
{
    private static readonly DateTime Start = new(2030, 5, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = Start.AddHours(2);

    [Fact]
    public void Limits_are_checked_before_adding_a_new_hold_or_attempt()
    {
        Rules.CheckUnpaidLimit(2);
        Assert.Throws<RuleError>(() => Rules.CheckUnpaidLimit(3));
        Rules.CheckAttemptLimit(4);
        Assert.Throws<RuleError>(() => Rules.CheckAttemptLimit(5));
    }

    [Fact]
    public void Drafts_may_be_cleared_but_require_valid_text_and_revision()
    {
        Rules.ValidateDraft(new DraftRequest("", 1));
        Rules.ValidateDraft(new DraftRequest(new string('x', 4000), 0));
        foreach (var answer in new[] { null, "a\0b", new string('x', 4001) })
            Assert.Equal(400, Assert.Throws<RuleError>(() => Rules.ValidateDraft(new DraftRequest(answer, 0))).Status);
        Assert.Throws<RuleError>(() => Rules.ValidateDraft(new DraftRequest("a", -1)));
    }

    [Fact]
    public void Holds_are_capped_by_both_deadlines()
    {
        Assert.Equal(Start.AddMinutes(-5), Rules.HoldUntil(Start.AddMinutes(-10), Start, 1));
        Assert.Equal(Start, Rules.HoldUntil(Start.AddMinutes(-1), Start, 1));
        Assert.Throws<RuleError>(() => Rules.HoldUntil(Start, Start, 1));
        Assert.Throws<RuleError>(() => Rules.HoldUntil(Start.AddHours(-1), Start, 0));
    }

    [Theory]
    [InlineData("held", -1, true)]
    [InlineData("confirmed", -1, true)]
    [InlineData("confirmed", 0, false)]
    [InlineData("pending", -1, false)]
    [InlineData("cancelled", -1, false)]
    public void Cancellation_depends_on_booking_state_and_start(string status, int offset, bool allowed)
    {
        var error = Record.Exception(() => Rules.CanCancel(status, Start.AddSeconds(offset), Start));
        if (allowed) Assert.Null(error);
        else Assert.IsType<RuleError>(error);
    }

    [Theory]
    [InlineData("held", 0)]
    [InlineData("pending", 1)]
    [InlineData("cancelled", 2)]
    [InlineData("confirmed", -1)]
    [InlineData("confirmed", 7200)]
    public void Rejects_invalid_submissions(string status, int offset) =>
        Assert.Throws<RuleError>(() => Rules.ValidateAnswer(status, Start.AddSeconds(offset), Start, End, "answer"));

    [Fact]
    public void Start_is_inclusive_and_answers_are_validated()
    {
        string Submit(string? value) => Rules.ValidateAnswer("confirmed", Start, Start, End, value);
        Assert.Equal("answer", Submit(" answer "));
        Assert.Equal(4000, Submit(new string('x', 4000)).Length);
        foreach (var value in new[] { null, "  ", new string('x', 4001) })
            Assert.Equal(400, Assert.Throws<RuleError>(() => Submit(value)).Status);
    }

    [Fact]
    public void Late_approval_is_voided_at_the_deadline()
    {
        Assert.Equal("approved", SimulatedPayment.Outcome(true, Start.AddTicks(-1), Start));
        Assert.Equal("voided", SimulatedPayment.Outcome(true, Start, Start));
        Assert.Equal("declined", SimulatedPayment.Outcome(false, Start.AddSeconds(-1), Start));
        Assert.Throws<RuleError>(() => SimulatedPayment.Create("unknown"));
    }
}
