using X360NetDrive.Server.Pis;

namespace X360NetDrive.Server.Http;

internal sealed class PiSettingsPage(SharedKey webKey, PiConfiguration configuration)
{
    public async Task Save(HttpContext context)
    {
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        if (!BasicAuth.Authenticate(context, webKey))
            return;
        if (!context.Request.HasFormContentType)
        {
            await Reject(context, StatusCodes.Status415UnsupportedMediaType, "Submit the Pi settings form.");
            return;
        }
        if (context.Request.ContentLength is > PiSetupPage.MaximumFormBytes)
        {
            await Reject(context, StatusCodes.Status413PayloadTooLarge, "The Pi settings form is too large.");
            return;
        }

        IFormCollection form;
        try
        {
            form = await context.Request.ReadFormAsync(context.RequestAborted);
        }
        catch (InvalidDataException)
        {
            await Reject(context, StatusCodes.Status400BadRequest, "The Pi settings form was invalid.");
            return;
        }
        if (form.Files.Count != 0 || form["csrf"].Count != 1 || form["addresses"].Count != 1 ||
            form["piKey"].Count != 1 || !PiSetupPage.IsFormTokenValid(form["csrf"].ToString(), webKey))
        {
            await Reject(context, StatusCodes.Status400BadRequest, "The Pi settings form expired or was invalid. Reload the page and try again.");
            return;
        }

        string key = form["piKey"].ToString().Trim();
        string addressesText = form["addresses"].ToString().Trim();
        PiAddress[] addresses;
        try
        {
            if (addressesText.Length > 2048)
                throw new ArgumentException("Pi addresses must be at most 2048 characters.");
            if (key.Length != 0)
            {
                _ = SharedKey.Parse(key);
                if (key == webKey.Value)
                    throw new ArgumentException("The Pi key must be different from the web UI password.");
            }
            addresses = addressesText.Length == 0 ? [] : addressesText.Split(',')
                .Select(PiAddress.Parse).Distinct().ToArray();
        }
        catch (ArgumentException error)
        {
            await Reject(context, StatusCodes.Status400BadRequest, error.Message);
            return;
        }

        await configuration.UpdateAsync(key.Length == 0 ? null : key, addresses, context.RequestAborted);
        response.StatusCode = StatusCodes.Status303SeeOther;
        response.Headers.Location = "/?pi-settings=saved";
    }

    private static async Task Reject(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync(message, context.RequestAborted);
    }
}
