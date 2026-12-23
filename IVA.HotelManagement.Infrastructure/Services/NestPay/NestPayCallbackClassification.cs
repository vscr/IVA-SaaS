namespace IVA.HotelManagement.Infrastructure.Services.NestPay;

public enum NestPayCallbackOutcome { Failed, Success, ReviewRequired }

/// <summary>Classifies a signature-verified callback; a missing or non-Approved response never holds inventory for review.</summary>
public static class NestPayCallbackClassification
{
    public static NestPayCallbackOutcome Classify(IReadOnlyDictionary<string, string?> fields, bool matchesPayment)
    {
        string? Get(string name) => fields.FirstOrDefault(f => f.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
        if (Get("Response") != "Approved") return NestPayCallbackOutcome.Failed;
        return Get("ProcReturnCode") == "00" && Get("mdStatus") == "1" && matchesPayment
            ? NestPayCallbackOutcome.Success : NestPayCallbackOutcome.ReviewRequired;
    }
}
