namespace PaymentsApi.Payments;

public static class CreatePaymentValidator
{
    public const int MaxIdempotencyKeyLength = 255;
    public const int MaxReferenceLength = 64;

    public static Dictionary<string, string[]> Validate(CreatePaymentRequest? request)
    {
        var errors = new Dictionary<string, string[]>();
        if (request is null)
        {
            errors["body"] = ["Request body is required."];
            return errors;
        }

        if (request.AmountMinor <= 0)
            errors[nameof(request.AmountMinor)] = ["Amount must be greater than zero (minor units)."];

        var currency = request.Currency;
        if (currency is null || currency.Length != 3 || !currency.All(char.IsAsciiLetter))
            errors[nameof(request.Currency)] = ["Currency must be a 3-letter ISO 4217 code."];

        if (request.Reference is { Length: > MaxReferenceLength })
            errors[nameof(request.Reference)] = [$"Reference must be at most {MaxReferenceLength} characters."];

        return errors;
    }
}
