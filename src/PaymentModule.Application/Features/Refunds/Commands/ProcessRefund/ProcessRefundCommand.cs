using MediatR;
using PaymentModule.Contracts.Refunds;

namespace PaymentModule.Application.Features.Refunds.Commands.ProcessRefund;

/// <summary>
/// Command to process a refund request.
/// A null <see cref="Amount"/> means a full refund.
/// There is no provider field: a refund always goes to the gateway recorded on the transaction.
/// </summary>
public record ProcessRefundCommand(
    string? RefundId,
    string? OrderId,
    string? TransactionId,
    string? Reason,
    string? CustomerRef,
    decimal? Amount = null
) : IRequest<RefundResponse>
{
    /// <summary>
    /// Builds the command from the shared wire request (HTTP body or RabbitMQ message).
    /// The customer is read from customer_ref. The old user_id name is not accepted.
    /// </summary>
    public static ProcessRefundCommand FromRequest(RefundRequest request)
    {
        var customerRef = request.CustomerRef;

        return new ProcessRefundCommand(
            request.RefundId,
            request.OrderId,
            request.TransactionId,
            request.Reason,
            customerRef?.Trim(),
            request.Amount);
    }
}
