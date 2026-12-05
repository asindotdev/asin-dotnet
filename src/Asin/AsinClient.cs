using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Asin;

/// <summary>
/// Official Asin API client. Create one instance and reuse it; it is thread-safe.
/// </summary>
public sealed partial class AsinClient : IDisposable
{
    /// <summary>Production API origin.</summary>
    public const string DefaultBaseUrl = "https://www.asin.dev/api/v1";

    /// <summary>Environment variable read when no API key is configured.</summary>
    public const string ApiKeyEnvironmentVariable = "ASIN_API_KEY";

    /// <summary>SDK version sent in the User-Agent header.</summary>
    public const string Version = "0.3.0";

    /// <summary>Default client-side deadline per request.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);

    /// <summary>Tasks run at the same time by <see cref="BatchAsync{TItem, TResult}"/>.</summary>
    public const int DefaultConcurrency = 10;

    /// <summary>Retries after a network error or a 408, 500, 502, 503 or 504 response.</summary>
    public const int MaxRetries = 3;

    /// <summary>Each retry waits this many times longer than the previous one (a Retry-After header wins).</summary>
    public const double RetryBackoffFactor = 1.5;

    /// <summary>Delay before the first retry.</summary>
    public static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>Longest delay between two attempts.</summary>
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    private static readonly int[] RetryableStatuses = { 408, 500, 502, 503, 504 };
    private static readonly string[] ErrorMessageKeys = { "error", "message", "error_message", "detail" };
    private static readonly Regex PathParameter = new(@"\{([^}]+)\}", RegexOptions.Compiled);

    // Null parameters are never sent; this value is sent as an explicit JSON null in a request body.
    private static readonly object ExplicitNull = new();

    private readonly string _apiKey;
    private readonly string _baseUrl;
    private readonly TimeSpan? _timeout;
    private readonly IReadOnlyDictionary<string, string> _headers;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly int _maxRetries;
    private readonly TimeSpan _retryDelay;

    /// <summary>Creates a client. Without options the API key is read from <c>ASIN_API_KEY</c>.</summary>
    /// <param name="options">Client configuration.</param>
    public AsinClient(AsinClientOptions? options = null)
    {
        options ??= new AsinClientOptions();
        var apiKey = options.ApiKey ?? Environment.GetEnvironmentVariable(ApiKeyEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new AsinConfigurationException(
                $"A non-blank Asin API key is required. Set ApiKey or {ApiKeyEnvironmentVariable}.");
        }
        if (apiKey.IndexOfAny(new[] { '\r', '\n' }) >= 0)
        {
            throw new AsinConfigurationException("The Asin API key cannot be used in an HTTP header.");
        }
        var baseUrl = (options.BaseUrl ?? DefaultBaseUrl).TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
        {
            throw new AsinConfigurationException("BaseUrl must be an absolute http or https URL.");
        }
        if (options.Timeout is { } timeout && timeout <= TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new AsinConfigurationException("Timeout must be positive or Timeout.InfiniteTimeSpan.");
        }

        if (options.MaxRetries is < 0)
        {
            throw new AsinConfigurationException("MaxRetries must be zero or more.");
        }
        if (options.RetryDelay is { } delay && delay < TimeSpan.Zero)
        {
            throw new AsinConfigurationException("RetryDelay must be zero or more.");
        }
        _maxRetries = options.MaxRetries ?? MaxRetries;
        _retryDelay = options.RetryDelay ?? DefaultRetryDelay;
        _apiKey = apiKey;
        _baseUrl = baseUrl;
        _timeout = options.Timeout == Timeout.InfiniteTimeSpan ? null : options.Timeout ?? DefaultTimeout;
        _headers = new Dictionary<string, string>(options.Headers);
        _ownsHttpClient = options.HttpClient is null;
        _httpClient = options.HttpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <summary>
    /// Sends any request, including endpoints released after this SDK version. GET parameters travel in
    /// the query string; POST parameters travel in a JSON body.
    /// </summary>
    /// <param name="method">GET, POST, PATCH or DELETE.</param>
    /// <param name="path">Path starting with "/"; <c>{name}</c> segments are filled from <paramref name="parameters"/>.</param>
    /// <param name="parameters">Parameters; null values are omitted.</param>
    /// <param name="options">Per-request options.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public Task<ApiResponse> RequestAsync(
        string method,
        string path,
        IEnumerable<KeyValuePair<string, object?>>? parameters = null,
        RequestOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SendAsync((method ?? string.Empty).ToUpperInvariant(), path, parameters, options, expectJson: false, cancellationToken);

    /// <summary>
    /// Removes a product's target price: sends <c>PATCH /products/{id}</c> with the body <c>{"target_price": null}</c>.
    /// </summary>
    /// <remarks><c>PATCH /products/{id}</c></remarks>
    /// <param name="id">product_id returned when the product was added.</param>
    /// <param name="options">Per-request options.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public Task<ApiResponse> ClearTargetPriceAsync(string id, RequestOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(id))
        {
            throw new AsinSerializationException("The \"id\" parameter is required.", "id");
        }
        var endpoint = Endpoints.All["update_product"];
        var parameters = new KeyValuePair<string, object?>[] { new("id", id), new("target_price", ExplicitNull) };
        return SendAsync(endpoint.Methods[0], endpoint.Path, parameters, options, endpoint.Json, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="task"/> for every item with at most <paramref name="concurrency"/> tasks in flight and
    /// returns one <see cref="BatchResult{T}"/> per item, in input order. A failing item never stops the others.
    /// </summary>
    /// <typeparam name="TItem">Input type.</typeparam>
    /// <typeparam name="TResult">Task result type.</typeparam>
    /// <param name="items">Inputs.</param>
    /// <param name="task">Work for one input, usually an endpoint call.</param>
    /// <param name="concurrency">Tasks in flight at the same time; default 10.</param>
    /// <param name="cancellationToken">Stops starting new tasks and is passed to each task.</param>
    public async Task<IReadOnlyList<BatchResult<TResult>>> BatchAsync<TItem, TResult>(
        IEnumerable<TItem> items,
        Func<TItem, CancellationToken, Task<TResult>> task,
        int concurrency = DefaultConcurrency,
        CancellationToken cancellationToken = default)
    {
        if (concurrency < 1)
        {
            throw new AsinConfigurationException("concurrency must be a positive integer.");
        }
        using var slots = new SemaphoreSlim(concurrency);
        var running = items.Select(async (item, index) =>
        {
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return new BatchResult<TResult>(index, await task(item, cancellationToken).ConfigureAwait(false), null);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return new BatchResult<TResult>(index, default, exception);
            }
            finally
            {
                slots.Release();
            }
        }).ToList();
        return await Task.WhenAll(running).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private Task<ApiResponse> CallAsync(
        string name, IAsinParams? parameters, RequestOptions? options, CancellationToken cancellationToken)
    {
        var endpoint = Endpoints.All[name];
        var method = options?.Method?.ToUpperInvariant() ?? endpoint.Methods[0];
        if (!endpoint.Methods.Contains(method))
        {
            throw new AsinConfigurationException(
                $"{endpoint.Path} supports {string.Join(", ", endpoint.Methods)}, not {method}.");
        }
        var values = parameters?.ToWire().ToList() ?? new List<KeyValuePair<string, object?>>();
        foreach (var required in endpoint.Required)
        {
            if (!values.Any(pair => pair.Key == required && pair.Value is not null))
            {
                throw new AsinSerializationException($"The \"{required}\" parameter is required.", required);
            }
        }
        return SendAsync(method, endpoint.Path, values, options, endpoint.Json, cancellationToken);
    }

    private async Task<ApiResponse> SendAsync(
        string method,
        string path,
        IEnumerable<KeyValuePair<string, object?>>? parameters,
        RequestOptions? options,
        bool expectJson,
        CancellationToken cancellationToken)
    {
        if (method is not ("GET" or "POST" or "PATCH" or "DELETE"))
        {
            throw new AsinConfigurationException($"Unsupported HTTP method: {method}.");
        }
        if (string.IsNullOrEmpty(path) || !path.StartsWith('/'))
        {
            throw new AsinConfigurationException("The request path must start with \"/\".");
        }

        var remaining = (parameters ?? Enumerable.Empty<KeyValuePair<string, object?>>())
            .Where(pair => pair.Value is not null)
            .ToList();
        var filledPath = PathParameter.Replace(path, match =>
        {
            var name = match.Groups[1].Value;
            var index = remaining.FindIndex(pair => pair.Key == name);
            if (index < 0)
            {
                throw new AsinSerializationException($"The \"{name}\" path parameter is required.", name);
            }
            var value = WireString(name, remaining[index].Value!);
            remaining.RemoveAt(index);
            return Uri.EscapeDataString(value);
        });

        var url = new StringBuilder(_baseUrl).Append(filledPath);
        byte[]? payload = null;
        if (method is "GET" or "DELETE")
        {
            var pairs = new List<string>();
            foreach (var (name, value) in remaining)
            {
                if (value is System.Collections.IEnumerable items && value is not string
                    && value is not System.Collections.IDictionary)
                {
                    foreach (var item in items)
                    {
                        if (item is not null)
                        {
                            pairs.Add(Uri.EscapeDataString(name) + "=" + Uri.EscapeDataString(WireString(name, item)));
                        }
                    }
                }
                else
                {
                    pairs.Add(Uri.EscapeDataString(name) + "=" + Uri.EscapeDataString(WireString(name, value!)));
                }
            }
            if (pairs.Count > 0)
            {
                url.Append('?').Append(string.Join("&", pairs));
            }
        }
        else
        {
            var body = new Dictionary<string, object?>();
            var queryPairs = new List<string>();
            foreach (var (name, value) in remaining)
            {
                // The API reads wait from the query string on POST /products/{id}/check.
                if (name == "wait" && path == "/products/{id}/check")
                {
                    queryPairs.Add(Uri.EscapeDataString(name) + "=" + Uri.EscapeDataString(WireString(name, value!)));
                    continue;
                }
                if (value is double number && (double.IsNaN(number) || double.IsInfinity(number)))
                {
                    throw new AsinSerializationException($"The \"{name}\" parameter must be a finite number.", name);
                }
                body[name] = ReferenceEquals(value, ExplicitNull) ? null : value;
            }
            if (queryPairs.Count > 0)
            {
                url.Append('?').Append(string.Join("&", queryPairs));
            }
            payload = JsonSerializer.SerializeToUtf8Bytes(body);
        }

        var maxRetries = Math.Max(options?.MaxRetries ?? _maxRetries, 0);
        for (var attempt = 0; ; attempt++)
        {
            var (raw, failure) = await AttemptAsync(method, url.ToString(), payload, options, cancellationToken).ConfigureAwait(false);
            if (raw is not null && raw.StatusCode >= 200 && raw.StatusCode <= 299)
            {
                return Decode(raw, expectJson);
            }
            if (attempt >= maxRetries || (raw is not null && !IsRetryable(raw)))
            {
                throw raw is not null ? CreateApiException(raw) : failure!;
            }
            var retryAfter = raw is not null && raw.Headers.TryGetValue("retry-after", out var values) && values.Count > 0
                ? values[0]
                : null;
            await Task.Delay(RetryDelay(attempt, retryAfter), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<(RawResponse? Raw, AsinTransportException? Failure)> AttemptAsync(
        string method, string url, byte[]? payload, RequestOptions? options, CancellationToken cancellationToken)
    {
        HttpContent? content = null;
        if (payload is not null)
        {
            content = new ByteArrayContent(payload);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        using var request = new HttpRequestMessage(new HttpMethod(method), url) { Content = content };
        request.Headers.TryAddWithoutValidation("Accept", "application/json, */*;q=0.8");
        request.Headers.TryAddWithoutValidation("User-Agent", "asin-dotnet/" + Version);
        foreach (var (name, value) in _headers)
        {
            request.Headers.Remove(name);
            request.Headers.TryAddWithoutValidation(name, value);
        }
        if (options is not null)
        {
            foreach (var (name, value) in options.Headers)
            {
                request.Headers.Remove(name);
                request.Headers.TryAddWithoutValidation(name, value);
            }
        }
        request.Headers.Remove("Authorization");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _apiKey);

        var timeout = options?.Timeout ?? _timeout;
        using var timeoutSource = timeout is { } t ? new CancellationTokenSource(t) : new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);

        try
        {
            using var response = await _httpClient.SendAsync(request, linked.Token).ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync(linked.Token).ConfigureAwait(false);
            var headers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in response.Headers.Concat(response.Content.Headers))
            {
                headers[header.Key.ToLowerInvariant()] = header.Value.ToList();
            }
            return (new RawResponse((int)response.StatusCode, headers, bytes), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            throw new AsinTransportException($"Asin request timed out after {timeout}.", exception);
        }
        catch (HttpRequestException exception)
        {
            return (null, new AsinTransportException("Asin request failed before an HTTP response was received.", exception));
        }
    }

    private static bool IsRetryable(RawResponse raw) => Array.IndexOf(RetryableStatuses, raw.StatusCode) >= 0;

    private TimeSpan RetryDelay(int attempt, string? retryAfter)
    {
        if (double.TryParse(retryAfter, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
        {
            return TimeSpan.FromSeconds(Math.Min(seconds, 60));
        }
        var milliseconds = _retryDelay.TotalMilliseconds * Math.Pow(RetryBackoffFactor, attempt);
        return TimeSpan.FromMilliseconds(Math.Min(milliseconds, MaxRetryDelay.TotalMilliseconds));
    }

    private static ApiResponse Decode(RawResponse raw, bool expectJson)
    {
        var result = new ApiResponse(raw);
        if (result.IsJson)
        {
            try
            {
                _ = result.Json;
            }
            catch (AsinResponseDecodingException exception)
            {
                throw new AsinResponseDecodingException(
                    "Asin returned a successful JSON response that could not be decoded.", raw, exception);
            }
        }
        else if (expectJson)
        {
            throw new AsinResponseDecodingException(
                "Asin returned a successful non-JSON response for a JSON operation.", raw);
        }
        return result;
    }

    internal static string WireString(string name, object value) => value switch
    {
        string text => text,
        bool flag => flag ? "true" : "false",
        double number when double.IsNaN(number) || double.IsInfinity(number) =>
            throw new AsinSerializationException($"The \"{name}\" parameter must be a finite number.", name),
        double number => number.ToString("R", CultureInfo.InvariantCulture),
        float number => ((double)number).ToString("R", CultureInfo.InvariantCulture),
        decimal number => number.ToString(CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ when value is System.Collections.IEnumerable => JsonSerializer.Serialize(value),
        _ => value.ToString() ?? string.Empty,
    };

    private static AsinApiException CreateApiException(RawResponse raw)
    {
        JsonElement? body = null;
        string? message = null;
        string? code = null;
        try
        {
            using var document = JsonDocument.Parse(raw.Body);
            body = document.RootElement.Clone();
        }
        catch (JsonException)
        {
        }
        if (body is { ValueKind: JsonValueKind.Object } element)
        {
            // The API answers {"error": {"code", "message"}}.
            if (element.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object)
            {
                if (nested.TryGetProperty("message", out var nestedMessage) && nestedMessage.ValueKind == JsonValueKind.String)
                {
                    message = nestedMessage.GetString();
                }
                if (nested.TryGetProperty("code", out var nestedCode) && nestedCode.ValueKind == JsonValueKind.String)
                {
                    code = nestedCode.GetString();
                }
            }
            foreach (var key in ErrorMessageKeys)
            {
                if (element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrEmpty(value.GetString()))
                {
                    message = value.GetString();
                    break;
                }
            }
        }
        return new AsinApiException(raw, body, message, code);
    }
}
