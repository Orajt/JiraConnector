using JiraConnector.Cli.Models.Export;

namespace JiraConnector.Cli.Models.Contracts;

/// <summary>
/// Manages human-in-the-loop approval of redacted images from _quarantine_images/
/// into ready_for_claude/.../images/.
/// </summary>
public interface IQuarantineService
{
    IReadOnlyList<QuarantineEntry> ListPendingImages(string bundleDirectory);

    Task<IReadOnlyList<QuarantineEntry>> ApproveImagesAsync(
        string bundleDirectory,
        bool approveAll,
        string? specificRelativeFile = null,
        CancellationToken cancellationToken = default);
}
