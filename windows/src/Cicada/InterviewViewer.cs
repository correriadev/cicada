using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Cicada.App;

sealed class InterviewViewer : IAsyncDisposable
{
    const int MaxPairAttempts = 8;
    readonly object gate = new();
    readonly WebApplication server;
    readonly DateTimeOffset expires = DateTimeOffset.UtcNow.AddMinutes(3);
    readonly string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    int pairAttempts;
    bool paired;
    Answer current = new("", "");

    public string Pin { get; } = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);
    public string Address => server.Urls.Single();

    sealed record Answer(string Status, string Text);
    sealed record PairRequest(string Pin);

    InterviewViewer(WebApplication server) => this.server = server;

    public static IPAddress? LocalAddress() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(network => network.OperationalStatus == OperationalStatus.Up)
        .SelectMany(network =>
        {
            var properties = network.GetIPProperties();
            return properties.UnicastAddresses.Where(address => address.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(address => (address.Address, HasGateway: properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork),
                    Wifi: network.NetworkInterfaceType == NetworkInterfaceType.Wireless80211));
        })
        .Where(route => IsPrivate(route.Address))
        .OrderByDescending(route => route.HasGateway)
        .ThenByDescending(route => route.Wifi)
        .Select(route => route.Address)
        .FirstOrDefault();

    static bool IsPrivate(IPAddress address) => address.GetAddressBytes() switch
    {
        [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _] => true,
        _ => false,
    };

    public static async Task<InterviewViewer> Start(IPAddress address)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(address, 0);
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 512;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
        });
        var server = builder.Build();
        var viewer = new InterviewViewer(server);
        var allowedHost = address.ToString();
        server.Use(async (context, next) =>
        {
            if (!string.Equals(context.Request.Host.Host, allowedHost, StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["Content-Security-Policy"] =
                "default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'; form-action 'none'; base-uri 'none'";
            await next(context);
        });
        server.MapGet("/", () => Results.Content(Page, "text/html; charset=utf-8"));
        server.MapPost("/api/pair", viewer.Pair);
        server.MapGet("/api/view", viewer.Read);
        try
        {
            await server.StartAsync();
            return viewer;
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    IResult Pair(PairRequest request)
    {
        lock (gate)
        {
            if (paired || DateTimeOffset.UtcNow >= expires || pairAttempts >= MaxPairAttempts)
                return Results.StatusCode(StatusCodes.Status410Gone);
            pairAttempts++;
            if (!FixedEquals(Pin, request.Pin)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            paired = true;
            return Results.Ok(new { token });
        }
    }

    IResult Read(HttpContext context)
    {
        lock (gate)
        {
            if (!paired || !FixedEquals("Bearer " + token, context.Request.Headers.Authorization.ToString()))
                return Results.Unauthorized();
            return Results.Ok(current);
        }
    }

    static bool FixedEquals(string expected, string? value) => value?.Length == expected.Length &&
        CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(expected), System.Text.Encoding.UTF8.GetBytes(value));

    public void Update(string status, string text)
    {
        lock (gate) current = new Answer(status, text);
    }

    public async ValueTask DisposeAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await server.StopAsync(deadline.Token); }
        finally { await server.DisposeAsync(); }
    }

    const string Page = """
        <!doctype html>
        <html lang="pt-BR">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Painel de entrevista</title>
        <style>
          :root { color-scheme: dark; font-family: system-ui, sans-serif; background: #141719; color: #f2f5f4; }
          body { margin: 0; padding: 24px; }
          main { max-width: 640px; margin: auto; }
          h1 { font-size: 1.45rem; margin: 0 0 1rem; }
          p { line-height: 1.55; }
          form { display: grid; gap: .65rem; }
          form[hidden] { display: none; }
          input, button { font: inherit; min-height: 44px; padding: .45rem .7rem; box-sizing: border-box; border-radius: 8px; }
          input { border: 1px solid #727d83; background: #22282b; color: inherit; }
          button { border: 0; background: #aee8d1; color: #12332c; font-weight: 650; }
          #status { color: #aebabe; }
          #answer { white-space: pre-wrap; overflow-wrap: anywhere; font-size: 1.03rem; line-height: 1.65; }
        </style>
        </head>
        <body>
        <main>
          <h1>Painel de entrevista</h1>
          <form id="pair">
            <label for="pin">Código exibido no Cicada</label>
            <input id="pin" inputmode="numeric" pattern="[0-9]{8}" minlength="8" maxlength="8" required>
            <button type="submit">Parear</button>
          </form>
          <p id="status" role="status"></p>
          <div id="answer" aria-live="polite"></div>
        </main>
        <script>
        const form = document.getElementById('pair');
        const pin = document.getElementById('pin');
        const statusView = document.getElementById('status');
        const answer = document.getElementById('answer');
        const button = form.querySelector('button');
        let token = sessionStorage.getItem('cicada-viewer');

        async function poll() {
          if (!token) return;
          try {
            const response = await fetch('/api/view', { headers: { Authorization: 'Bearer ' + token } });
            if (response.status === 401) {
              token = null;
              sessionStorage.removeItem('cicada-viewer');
              statusView.textContent = 'Pareie novamente com o Cicada.';
              answer.textContent = '';
              form.hidden = false;
              return;
            }
            if (!response.ok) throw new Error();
            const current = await response.json();
            const message = current.status || (current.text ? '' : 'Aguardando uma dica no Cicada.');
            if (statusView.textContent !== message) statusView.textContent = message;
            if (answer.textContent !== current.text) answer.textContent = current.text;
          } catch {
            statusView.textContent = 'Conexão interrompida. Confira se a tela do celular continua ativa no Cicada.';
            answer.textContent = '';
          }
          setTimeout(poll, 1000);
        }

        form.addEventListener('submit', async event => {
          event.preventDefault();
          button.disabled = true;
          try {
            const response = await fetch('/api/pair', {
              method: 'POST', headers: { 'Content-Type': 'application/json' },
              body: JSON.stringify({ pin: pin.value })
            });
            if (response.status === 410) {
              statusView.textContent = 'Pareamento indisponível. Reinicie a tela do celular no Cicada.';
              return;
            }
            if (response.status === 403) {
              statusView.textContent = 'Código incorreto.';
              return;
            }
            if (!response.ok) throw new Error();
            ({ token } = await response.json());
            sessionStorage.setItem('cicada-viewer', token);
            pin.value = '';
            form.hidden = true;
            await poll();
          } catch {
            statusView.textContent = 'Não foi possível conectar ao Cicada.';
          } finally {
            button.disabled = false;
          }
        });

        if (token) { form.hidden = true; poll(); }
        </script>
        </body>
        </html>
        """;
}
