namespace Jellyfin.Plugin.Janthina.Models;

public sealed record SheetStatus(string Status, long Revision, long EditRevision);

public sealed record SheetRequest(
    Guid UserId, MediaRequestDto Request, long Revision, long AcknowledgedRevision, long EditRevision, long StatusRevision)
{
    public bool Pending => Revision != AcknowledgedRevision;
}
