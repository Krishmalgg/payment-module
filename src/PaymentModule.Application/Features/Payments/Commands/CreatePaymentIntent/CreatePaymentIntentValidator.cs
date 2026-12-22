using FluentValidation;

namespace PaymentModule.Application.Features.Payments.Commands.CreatePaymentIntent;

public class CreatePaymentIntentValidator : AbstractValidator<CreatePaymentIntentCommand>
{
    public CreatePaymentIntentValidator()
    {
        // Only the currency's FORMAT is checked here. Whether it is accepted depends on the
        // gateway, which is not known until the handler has looked at any stored card, so
        // CreatePaymentIntentCommandHandler checks it against IPaymentGateway.SupportedCurrencies.

        RuleFor(x => x.Amount)
            .GreaterThan(0)
            .WithMessage("Amount must be greater than zero");

        RuleFor(x => x.Amount)
            .LessThanOrEqualTo(1000000)
            .WithMessage("Amount cannot exceed 1,000,000");

        RuleFor(x => x.Currency)
            .NotEmpty()
            .WithMessage("Currency is required");

        RuleFor(x => x.Currency)
            .Must(BeIso4217Shaped)
            .When(x => !string.IsNullOrWhiteSpace(x.Currency))
            .WithMessage("Currency must be a three-letter ISO 4217 code (e.g., LKR, USD, EUR)");
    }

    private static bool BeIso4217Shaped(string currency) =>
        !string.IsNullOrWhiteSpace(currency)
        && currency.Length == 3
        && currency.All(char.IsLetter);
}
