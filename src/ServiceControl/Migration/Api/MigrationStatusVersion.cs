#nullable enable
namespace ServiceControl.Migration.Api;

using System.Linq;
using ServiceControl.Infrastructure;
using Contracts = ServiceControl.Api.Contracts;

/// <summary>
/// The entity tag of a status response. Every rendered row field is written only through a save that increments the
/// row's Version, and the derived fields are pure functions of the rows, the cancel marker, the copier's snapshot, the
/// settings and the clock, so these terms cover everything the body shows. The caller's view is a term too, because the
/// body hides error text from a reader and two callers with different views must never share a tag. Each category adds
/// its stored state, because a category with no row and the row its start writes can share a Version, and the two copy
/// range fields that move without its Version: the earliest date, which follows the clock and moves at most once per UTC
/// day while the category takes a date, and whether no lower bound is accepted, which follows the settings. The running
/// category's rate, which the projection rounds to one decimal, is a summary term, so a cached response never carries a
/// stale rate.
/// </summary>
static class MigrationStatusVersion
{
    public static DataVersion Of(Contracts.MigrationStatus status, bool errorsVisible) =>
        DataVersion.OverRows(
        [
            ("phase", status.Phase.ToString()),
            ("cancel_requested_at", status.CancelRequestedAt),
            ("host_opened_at", status.HostOpenedAt),
            ("run_state", status.Copier.RunState.ToString()),
            ("current_category_id", status.Copier.CurrentCategoryId),
            ("started_at", status.Copier.StartedAt),
            ("stopped_at", status.Copier.StoppedAt),
            ("has_error", status.Copier.HasError),
            ("last_error", status.Copier.LastError),
            ("errors_visible", errorsVisible),
            ("rows_per_second", status.Categories.FirstOrDefault(category => category.RowsPerSecond is not null)?.RowsPerSecond),
            ("categories", status.Categories.Count)
        ],
        status.Categories.InContractOrder(),
        category => [category.CategoryId, category.Version, category.StoredState?.ToString(), category.CopyRange?.Earliest, category.CopyRange?.AcceptsNoLowerBound]);
}
