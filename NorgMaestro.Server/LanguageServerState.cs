using System.Collections.ObjectModel;
using NorgMaestro.Server.Parser;
using NorgMaestro.Server.Rpc;

namespace NorgMaestro.Server;

public class LanguageServerState
{
    private readonly Dictionary<Uri, Document> _documents = [];
    private readonly Dictionary<Uri, HashSet<ReferenceLocation>> _references = [];
    private readonly Dictionary<string, Uri> _workspaces = [];
    private Uri? _workspaceRoot;
    private DiagnosticSeverity _unresolvedLinkSeverity = DiagnosticSeverity.Warning;

    public ReadOnlyDictionary<Uri, Document> Documents => _documents.AsReadOnly();
    public ReadOnlyDictionary<Uri, HashSet<ReferenceLocation>> References =>
        _references.AsReadOnly();
    public ReadOnlyDictionary<string, Uri> Workspaces => _workspaces.AsReadOnly();
    public Uri? WorkspaceRoot => _workspaceRoot;
    public DiagnosticSeverity UnresolvedLinkSeverity => _unresolvedLinkSeverity;

    public async Task Initialize(Uri rootUri, IEnumerable<WorkspaceFolder>? workspaceFolders = null)
    {
        await Initialize(rootUri, workspaceFolders, null);
    }

    public async Task Initialize(
        Uri rootUri,
        IEnumerable<WorkspaceFolder>? workspaceFolders,
        InitializationOptions? initializationOptions
    )
    {
        _workspaceRoot = rootUri;
        _unresolvedLinkSeverity = ParseSeverity(
            initializationOptions?.Diagnostics?.UnresolvedLinkSeverity
        );
        _workspaces.Clear();
        foreach (WorkspaceFolder workspace in workspaceFolders ?? [])
        {
            _workspaces[workspace.Name] = workspace.Uri;
        }

        foreach (
            string note in Directory.GetFiles(
                rootUri.LocalPath,
                "*.norg",
                SearchOption.AllDirectories
            )
        )
        {
            _ = await UpdateDocument(new Uri(Path.GetFullPath(note)));
        }
    }

    public async Task<Document?> UpdateDocument(Uri fileUri)
    {
        string[] content = File.ReadAllLines(fileUri.LocalPath);
        return await UpdateDocument(fileUri, content);
    }

    public async Task<Document?> UpdateDocument(Uri fileUri, string[] content)
    {
        RemoveReferencesFromDocument(fileUri);

        var metadata = await NorgParser.GetMetadata(fileUri, content);
        var references = NorgParser.GetReferences(fileUri, content);
        var doc = new Document()
        {
            Uri = fileUri,
            Metadata = metadata,
            Content = content,
        };

        _documents[fileUri] = doc;
        foreach (KeyValuePair<Uri, HashSet<ReferenceLocation>> refKvp in references)
        {
            if (_references.TryGetValue(refKvp.Key, out HashSet<ReferenceLocation>? existing))
            {
                existing.UnionWith(refKvp.Value);
                continue;
            }

            _references[refKvp.Key] = new HashSet<ReferenceLocation>(refKvp.Value);
        }

        return doc;
    }

    public void RemoveDocument(Uri fileUri)
    {
        RemoveReferencesFromDocument(fileUri);
        _documents.Remove(fileUri);
    }

    public Dictionary<Uri, Diagnostic[]> GetDiagnostics()
    {
        Dictionary<Uri, List<Diagnostic>> diagnosticsByDoc = [];

        foreach ((Uri targetUri, HashSet<ReferenceLocation> locations) in _references)
        {
            if (_documents.ContainsKey(targetUri))
            {
                continue;
            }

            foreach (ReferenceLocation location in locations)
            {
                Uri sourceUri = new(location.Location.Uri);
                if (
                    diagnosticsByDoc.TryGetValue(sourceUri, out List<Diagnostic>? diagnostics)
                    is false
                )
                {
                    diagnostics = [];
                    diagnosticsByDoc[sourceUri] = diagnostics;
                }

                diagnostics.Add(
                    new()
                    {
                        Severity = _unresolvedLinkSeverity,
                        Range = location.Location.Range,
                        Message = $"Unresolved note link: {targetUri.AbsolutePath}",
                        Source = "norgmaestro",
                    }
                );
            }
        }

        return diagnosticsByDoc.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ToArray());
    }

    private void RemoveReferencesFromDocument(Uri fileUri)
    {
        foreach ((Uri targetUri, HashSet<ReferenceLocation> locations) in _references.ToArray())
        {
            locations.RemoveWhere(reference => reference.Location.Uri == fileUri.AbsoluteUri);
            if (locations.Count == 0)
            {
                _references.Remove(targetUri);
            }
        }
    }

    internal Uri ResolveLinkUri(NorgLink link)
    {
        string filePath = link.File;
        if (filePath.StartsWith("$/"))
        {
            if (_workspaceRoot is null)
            {
                return ToNorgUri(
                    Path.Join(
                        Directory.GetParent(link.NorgFile.AbsolutePath)!.FullName,
                        filePath[2..]
                    )
                );
            }
            return ToNorgUri(Path.Join(_workspaceRoot.LocalPath, filePath[2..]));
        }

        if (filePath.StartsWith('$'))
        {
            int slashIndex = filePath.IndexOf('/');
            if (slashIndex > 1)
            {
                string workspaceName = filePath[1..slashIndex];
                string workspaceRelativePath = filePath[(slashIndex + 1)..];
                if (_workspaces.TryGetValue(workspaceName, out Uri? workspaceUri))
                {
                    return ToNorgUri(Path.Join(workspaceUri.LocalPath, workspaceRelativePath));
                }
            }
        }

        if (filePath.StartsWith("~/"))
        {
            string homePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return ToNorgUri(Path.Join(homePath, filePath[2..]));
        }

        if (Path.IsPathRooted(filePath))
        {
            return ToNorgUri(filePath);
        }

        string parent = Directory.GetParent(link.NorgFile.AbsolutePath)!.FullName;
        return ToNorgUri(Path.Join(parent, filePath));
    }

    internal bool TryGetTitleTarget(Uri sourceUri, Position position, out Uri targetUri)
    {
        targetUri = sourceUri;
        if (_documents.TryGetValue(sourceUri, out Document? doc) is false)
        {
            return false;
        }

        MetaField? title = doc.Metadata.Title;
        if (title is null)
        {
            return false;
        }

        if (IsPositionWithinRange(position, title.Range) is false)
        {
            return false;
        }

        targetUri = sourceUri;
        return true;
    }

    internal bool TryResolveTargetUriAtPosition(
        Uri sourceUri,
        Position position,
        string line,
        out Uri targetUri
    )
    {
        targetUri = sourceUri;

        NorgLink? link = NorgParser.ParseLink(sourceUri, position, line);
        if (link is not null)
        {
            targetUri = ResolveLinkUri(link);
            return true;
        }

        return TryGetTitleTarget(sourceUri, position, out targetUri);
    }

    internal void UpdateTitleInState(Uri targetUri, string newTitle)
    {
        if (_documents.TryGetValue(targetUri, out Document? doc) is false)
        {
            return;
        }

        MetaField? oldTitle = doc.Metadata.Title;
        if (oldTitle is null)
        {
            return;
        }

        TextRange newRange = new()
        {
            Start = oldTitle.Range.Start,
            End = new()
            {
                Line = oldTitle.Range.Start.Line,
                Character = oldTitle.Range.Start.Character + (uint)newTitle.Length,
            },
        };

        MetaField updatedTitle = oldTitle with { Name = newTitle, Range = newRange };
        NeorgMetadata updatedMetadata = doc.Metadata with { Title = updatedTitle };
        _documents[targetUri] = doc with { Metadata = updatedMetadata };
    }

    internal static bool IsPositionWithinRange(Position position, TextRange range)
    {
        if (position.Line < range.Start.Line || position.Line > range.End.Line)
        {
            return false;
        }

        if (position.Line == range.Start.Line && position.Character < range.Start.Character)
        {
            return false;
        }

        if (position.Line == range.End.Line && position.Character > range.End.Character)
        {
            return false;
        }

        return true;
    }

    private static Uri ToNorgUri(string path)
    {
        string norgPath = path.EndsWith(".norg") ? path : path + ".norg";
        return new Uri(Path.GetFullPath(norgPath));
    }

    private static DiagnosticSeverity ParseSeverity(string? severity)
    {
        if (string.IsNullOrWhiteSpace(severity))
        {
            return DiagnosticSeverity.Warning;
        }

        return severity.Trim().ToLowerInvariant() switch
        {
            "error" => DiagnosticSeverity.Error,
            "warning" => DiagnosticSeverity.Warning,
            "information" => DiagnosticSeverity.Information,
            "info" => DiagnosticSeverity.Information,
            "hint" => DiagnosticSeverity.Hint,
            _ => DiagnosticSeverity.Warning,
        };
    }

    private Dictionary<Uri, HashSet<ReferenceLocation>> GetReferences(Uri fileUri, string[] content)
    {
        Dictionary<Uri, HashSet<ReferenceLocation>> references = [];
        foreach (NorgLink link in NorgParser.ParseLinks(fileUri, content))
        {
            Uri resolvedUri = ResolveLinkUri(link);
            string line = content[(int)link.AbsoluteRange.Start.Line];
            ReferenceLocation refLocation = new()
            {
                Line = line,
                Location = new() { Uri = fileUri.AbsoluteUri, Range = link.AbsoluteRange },
            };

            references[resolvedUri] = references.TryGetValue(
                resolvedUri,
                out HashSet<ReferenceLocation>? value
            )
                ? ([.. value, refLocation])
                : ([refLocation]);
        }

        return references;
    }
}

public record Document
{
    public required Uri Uri { get; init; }
    public required NeorgMetadata Metadata { get; init; }
    public required string[] Content { get; init; }
}
