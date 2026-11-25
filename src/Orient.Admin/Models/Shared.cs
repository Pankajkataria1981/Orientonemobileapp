using Orient.Admin.Infrastructure;

namespace Orient.Admin.Models;

public sealed record PagerModel(int Page, int TotalPages, int Total)
{
    public static PagerModel Of<T>(PagedList<T> list) => new(list.Page, list.TotalPages, list.Total);
}

public sealed record SortHeaderModel(string Key, string Title);

public sealed record StatusPageModel(int StatusCode, string Title, string Message);

public sealed record ReviewPanelModel(string Action, Guid Id, byte CurrentStatus, bool CanReview, IReadOnlyList<Orient.Admin.Data.ApprovalRow> History);
