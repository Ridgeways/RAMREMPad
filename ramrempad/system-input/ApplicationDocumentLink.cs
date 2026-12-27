using System;
using System.Text.Json;

internal sealed partial class EditorEngine
{
    internal DocumentReply SendDocument(DocumentCommand request) =>
        EngineChannel.DecodeBody<DocumentReply>(Call(new(EngineOp.ApplicationDocuments,
            Text: EngineChannel.EncodeBody(request))).Text);
}

// One profile owner serves both the system input and ordinary editor tabs.
internal sealed partial class SystemInputHost
{
    private ApplicationDocuments localDocuments;
    private ApplicationDocuments LocalDocuments => localDocuments ??= new(profile);
    internal event Action<Guid> DocumentChanged;
    private DocumentInfo[] links;

    // [] is the existing format after the last unlink. Checking the file
    // metadata once does not construct a store or open a document.
    internal bool HasApplicationFiles { get; private set; }
    internal bool HasActiveApplicationFiles => HasApplicationFiles && (links == null || Array.Exists(links, item => item.Enabled));

    internal bool RecordInBackground
    {
        get => ApplicationDocumentFiles.RecordInBackground(profile);
        set => ApplicationDocumentFiles.SetRecordInBackground(profile, value);
    }

    // The resident may start at login before an editor exists. No per-key
    // setting or process check: the input pipe only sees the current routes.
    private ApplicationDocuments InputDocuments(bool editorConnected)
    {
        if (!HasApplicationFiles || (!editorConnected && !RecordInBackground)) return null;
        if (LocalDocuments.HasLinks) return localDocuments;
        ReleaseEmptyStore();
        return null;
    }

    internal void EditorConnected()
    {
        localDocuments?.RestorePending();
        pipe?.SetDocuments(InputDocuments(editorConnected: true));
    }

    internal void EditorDisconnected()
    {
        DetachDocuments();
        if (localDocuments == null || (pipe != null && RecordInBackground)) return;

        // Stop routing before the final save. Keep the persisted links and
        // per-app pause states intact for the next editor session.
        pipe?.SetDocuments(null);
        composition?.ClearLinkedContext();
        if (localDocuments.Close(keepPending: true)) localDocuments = null;
    }

    private void ReleaseEmptyStore()
    {
        pipe?.SetDocuments(null);
        localDocuments?.Dispose();
        localDocuments = null;
        HasApplicationFiles = false;
    }

    internal DocumentInfo FindApplicationFile(string path)
    {
        if (!HasApplicationFiles) return null;
        links ??= Documents(new(DocumentAction.List)).Items;
        return Array.Find(links, item => string.Equals(item.File, path, StringComparison.OrdinalIgnoreCase));
    }

    // Read the editor's existing JSON envelope without caching the editor DTO
    // graph and generated serializers in the resident input process.
    internal string DocumentMessage(string text)
    {
        var reply = Documents(ReadCommand(text));
        var bytes = new System.Buffers.ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(bytes))
        {
            json.WriteStartObject();
            if (reply.Items != null)
            {
                json.WriteStartArray(nameof(reply.Items));
                foreach (var item in reply.Items)
                {
                    json.WriteStartObject();
                    ApplicationDocumentFiles.WriteLink(json, item.Id, item.Program, item.File, item.Enabled);
                    json.WriteNumber(nameof(item.Version), item.Version);
                    json.WriteNumber(nameof(item.Size), item.Size);
                    json.WriteNumber(nameof(item.Stamp), item.Stamp);
                    json.WriteBoolean(nameof(item.StorageError), item.StorageError);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            }
            if (reply.Text != null) json.WriteString(nameof(reply.Text), reply.Text);
            json.WriteNumber(nameof(reply.Trim), reply.Trim);
            if (reply.Folder != null) json.WriteString(nameof(reply.Folder), reply.Folder);
            json.WriteBoolean(nameof(reply.StorageError), reply.StorageError);
            json.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(bytes.WrittenSpan);
    }

    private static DocumentCommand ReadCommand(string text)
    {
        using var body = JsonDocument.Parse(text);
        var root = body.RootElement;
        return new((DocumentAction)root.GetProperty(nameof(DocumentCommand.Action)).GetInt32(),
            root.GetProperty(nameof(DocumentCommand.Id)).GetGuid(),
            root.TryGetProperty(nameof(DocumentCommand.Program), out var program) ? program.GetString() : null,
            root.TryGetProperty(nameof(DocumentCommand.File), out var file) ? file.GetString() : null,
            root.GetProperty(nameof(DocumentCommand.Version)).GetInt64(),
            root.GetProperty(nameof(DocumentCommand.Existing)).GetBoolean());
    }

    internal DocumentReply Documents(DocumentCommand request)
    {
        if (request == null) throw new InvalidOperationException("缺少应用文档操作。");
        DocumentReply result;
        if (link?.Shared == true)
            result = link.SendDocument(request);
        else
        {
            try { result = LocalDocuments.Execute(request); }
            finally
            {
                if (localDocuments is { HasLinks: false }) ReleaseEmptyStore();
            }
            if (request.Action == DocumentAction.Link) pipe?.SetDocuments(localDocuments);
        }
        if (result == null) throw new InvalidOperationException("应用文档暂时不可用。");
        if (request.Action is DocumentAction.Link or DocumentAction.Pause or DocumentAction.Resume or
            DocumentAction.Remove or DocumentAction.List)
        {
            links = result.Items;
            HasApplicationFiles = links.Length != 0;
        }
        if (request.Action is DocumentAction.Pause or DocumentAction.Remove or DocumentAction.Saved or DocumentAction.Resume or DocumentAction.Link)
        {
            composition?.ClearLinkedContext();
            if (request.Action != DocumentAction.Saved) DocumentChanged?.Invoke(request.Id);
        }
        return result;
    }

    internal void DetachDocuments() => links = null;
}

public sealed partial class TypingWindow
{
    internal sealed partial class SystemComposition
    {
        internal void ClearLinkedContext()
        {
            if (!input.linkedInputDocument || disposed) return;
            ClearSurroundings();
            input.CancelDraftCandidateRequest();
            input.linkedInputDocument = false;
            if (input.HasComposition) input.RefreshComposition();
        }
    }
}
