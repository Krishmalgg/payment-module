namespace PaymentModule.Infrastructure.Configuration;

public class PaperMakerOptions
{
    public string NotificationUrl { get; set; } = string.Empty;
    public List<string> ApiKeys { get; set; } = [];
    public List<string> HmacSecrets { get; set; } = [];

    public static bool IsWebhookDestinationAllowed(Uri destination, bool allowLoopbackHttp = false) =>
        destination.IsAbsoluteUri
        && destination.UserInfo.Length == 0
        && destination.Fragment.Length == 0
        && (destination.Scheme == Uri.UriSchemeHttps
            || (allowLoopbackHttp && destination.IsLoopback && destination.Scheme == Uri.UriSchemeHttp));
}
