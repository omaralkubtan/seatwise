namespace Seatwise;

public sealed class RuleError(string message, int status = 409, string? code = null) : Exception(message)
{
    public int Status => status;
    public string? Code => code;

    public static RuleError KeyConflict() =>
        new("This request key belongs to a different request.", 409, "idempotency_conflict");
}

public static class Rules
{
    private const int MaxUnpaidBookings = 3;
    private const int MaxPaymentAttempts = 5;
    private const int MaxAnswerLength = 4000;

    public static void CheckUnpaidLimit(int unpaid)
    {
        if (unpaid >= MaxUnpaidBookings)
            throw new RuleError($"Finish or release one of your {MaxUnpaidBookings} unpaid seats first.");
    }

    public static void CheckAttemptLimit(int attempts)
    {
        if (attempts >= MaxPaymentAttempts)
            throw new RuleError("Payment attempt limit reached. Release the seat and book again.");
    }

    public static void ValidateDraft(DraftRequest draft)
    {
        // Clearing the text is valid for a draft. Final answers must be nonblank.
        if (draft.Answer is null || draft.Answer.Length > MaxAnswerLength ||
            draft.Answer.Contains('\0') || draft.Revision < 0)
            throw new RuleError("Invalid draft.", 400);
    }

    public static DateTime HoldUntil(DateTime now, DateTime start, int available)
    {
        if (now >= start) throw new RuleError("Registration has closed.", code: "registration_closed");
        if (available <= 0) throw new RuleError("The last seat has been taken.", code: "session_full");
        var deadline = now.AddMinutes(5);
        return deadline < start ? deadline : start;
    }

    public static void CanCancel(string status, DateTime now, DateTime start)
    {
        if (now >= start) throw new RuleError("The exam has already started.");
        if (status == "pending") throw new RuleError("Wait for the payment result before cancelling.");
        if (status is not ("held" or "confirmed")) throw new RuleError("This booking is no longer active.");
    }

    public static void CheckWindow(string status, DateTime now, DateTime start, DateTime end)
    {
        if (status != "confirmed") throw new RuleError("A confirmed booking is required.");
        if (now < start || now >= end) throw new RuleError("The exam is not open.", code: "exam_closed");
    }

    public static string ValidateAnswer(string status, DateTime now, DateTime start, DateTime end, string? answer)
    {
        CheckWindow(status, now, start, end);
        if (string.IsNullOrWhiteSpace(answer) || answer.Length > MaxAnswerLength || answer.Contains('\0'))
            throw new RuleError("Enter an answer of up to 4,000 characters.", 400);
        return answer.Trim();
    }
}

public record PaymentRequest(Guid AttemptId);
public record SubmissionRequest(string? Answer);
public record DraftRequest(string? Answer, int Revision);

public record SimulatedPayment(bool Approve, int DelaySeconds)
{
    public static SimulatedPayment Create(string? scenario) => scenario switch
    {
        "approve" => new(true, 0),
        "decline" => new(false, 0),
        "late-approve" => new(true, 8),
        "late-decline" => new(false, 8),
        _ => throw new RuleError("Choose a valid payment scenario.", 400)
    };

    public static string Outcome(bool approve, DateTime now, DateTime expires) =>
        now >= expires ? "voided" : approve ? "approved" : "declined";
}
