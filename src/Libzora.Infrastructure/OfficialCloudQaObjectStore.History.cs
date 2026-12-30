using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

internal sealed record CloudHistoryAction(Guid Id, string Action, long Cursor);
internal sealed record CloudHistoryItem(Guid Id, string Device, string Key, DateTimeOffset CreatedAt, string Kind, long Bytes);
// Zero is a valid initial/reset cursor and epoch, not a substitute for missing fields.
internal sealed record CloudHistoryView([property: JsonRequired] long Cursor, [property: JsonRequired] long Epoch,
    [property: JsonRequired] long SharedBytes, CloudHistoryItem[] Items);

internal sealed partial class OfficialCloudQaObjectStore
{
    public long RestoreEpoch { get; private set; }
    public long WriteEpoch => _restoreCursor is null ? RestoreEpoch : checked(RestoreEpoch + 1);
    private Guid? _restoreSource;
    private long? _restoreCursor;

    public void PrepareRestore(Guid source, long cursor)
    {
        if (_exportOnly is not null || VerifiedDeltaProtocol() != 7 || source == Guid.Empty || cursor != DeltaCursor)
            throw InvalidWire();
        _restoreSource = source;
        _restoreCursor = cursor;
    }

    public async Task<CloudHistoryView> HistoryAsync(CloudHistoryAction? action, CancellationToken token)
    {
        var scope = await ScopeAsync(token, mutation: action is not null);
        if (!_product || _exportOnly is not null || VerifiedDeltaProtocol() != 7) throw InvalidWire();
        using var body = action is null ? null : ReclamationContent(action, CloudReclamationJson.Default.CloudHistoryAction);
        HttpResponseMessage response;
        try
        {
            response = await _accounts.SendOfficialCloudUploadControlAsync(scope, _controlOrigin,
                action is null ? HttpMethod.Get : HttpMethod.Post, "history", body, token,
                syncGeneration: _settings.OfficialCloudGeneration);
        }
        catch (HttpRequestException error) when (action is null)
        {
            if (error.StatusCode is { } status) throw HistoryServiceFailure(status);
            if (error.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError
                or HttpRequestError.SecureConnectionError) throw OfficialCloudWorkerUpload.TransportFailure(error, "control");
            throw new IOException(UiText.Get("官方云同步暂不可用，请稍后重试。"));
        }
        using (response)
        {
            try { RequireReclamationStatus(response); }
            // Preserve typed failures (auth, quota, throttling, conflicts) and reset instructions.
            catch (IOException error) when (action is null && error.GetType() == typeof(IOException))
            {
                throw HistoryServiceFailure(response.StatusCode);
            }
            if (action is null && response.StatusCode != HttpStatusCode.OK) throw InvalidHistory();
            return await ReadHistoryAsync(response.Content, token);
        }
    }

    private static HttpRequestException HistoryServiceFailure(HttpStatusCode status) =>
        new(HttpRequestError.InvalidResponse, (int)status >= 400
            ? UiText.Get("官方云服务暂不可用（HTTP {0}），请稍后重试。", (int)status)
            : UiText.Get("官方云同步暂不可用，请稍后重试。"), statusCode: status);

    private static InvalidDataException InvalidHistory() => new(UiText.Get("官方云同步暂不可用，请稍后重试。"));

    private async Task<CloudHistoryView> ReadHistoryAsync(HttpContent content, CancellationToken token)
    {
        const int limit = 512 * 1024;
        if (content.Headers.ContentLength > limit) throw InvalidHistory();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        CloudHistoryView view;
        try
        {
            await content.LoadIntoBufferAsync(limit).WaitAsync(deadline.Token);
            await using var stream = await content.ReadAsStreamAsync(deadline.Token);
            view = await JsonSerializer.DeserializeAsync(stream, CloudReclamationJson.Default.CloudHistoryView, deadline.Token)
                ?? throw InvalidHistory();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException(UiText.Get("官方云连接超时，请检查网络或代理设置后重试。"));
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or IOException or HttpRequestException)
        {
            throw InvalidHistory();
        }
        if (view.Items is not { Length: <= 256 } || view.Cursor < DeltaCursor || view.Epoch != RestoreEpoch
            || view.SharedBytes < 0) throw InvalidHistory();
        var ids = new HashSet<Guid>();
        foreach (var item in view.Items)
        {
            if (item is null || !ids.Add(item.Id) || item.Id == Guid.Empty || item.Bytes <= 0
                || item.Kind is not ("manual" or "auto" or "protection") || !IsLowerHex32(item.Device)
                || (item.Key != $"{ObjectNamespace}history/{item.Id:N}.bin"
                    && item.Key != $"{ObjectNamespace}devices/{item.Device}/snapshot.bin")) throw InvalidHistory();
        }
        return view;
    }
}
