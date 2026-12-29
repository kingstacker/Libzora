using System.Net.Http.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

internal sealed record CloudHistoryAction(Guid Id, string Action, long Cursor);
internal sealed record CloudHistoryItem(Guid Id, string Device, string Key, DateTimeOffset CreatedAt, string Kind, long Bytes);
internal sealed record CloudHistoryView(long Cursor, long Epoch, long SharedBytes, CloudHistoryItem[] Items);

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
        using var response = await _accounts.SendOfficialCloudUploadControlAsync(scope, _controlOrigin,
            action is null ? HttpMethod.Get : HttpMethod.Post, "history", body, token,
            syncGeneration: _settings.OfficialCloudGeneration);
        RequireReclamationStatus(response);
        await response.Content.LoadIntoBufferAsync(512 * 1024).WaitAsync(token);
        var view = await response.Content.ReadFromJsonAsync(CloudReclamationJson.Default.CloudHistoryView, token) ?? throw InvalidWire();
        if (view.Items is not { Length: <= 256 } || view.Cursor < DeltaCursor || view.Epoch != RestoreEpoch
            || view.SharedBytes < 0) throw InvalidWire();
        var ids = new HashSet<Guid>();
        foreach (var item in view.Items)
        {
            if (item is null || !ids.Add(item.Id) || item.Id == Guid.Empty || item.Bytes <= 0
                || item.Kind is not ("manual" or "auto" or "protection") || !IsLowerHex32(item.Device)
                || (item.Key != $"{ObjectNamespace}history/{item.Id:N}.bin"
                    && item.Key != $"{ObjectNamespace}devices/{item.Device}/snapshot.bin")) throw InvalidWire();
        }
        return view;
    }
}
