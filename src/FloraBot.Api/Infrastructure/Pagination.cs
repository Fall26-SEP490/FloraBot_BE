namespace FloraBot.Api.Infrastructure;

/// <summary>A bounded page of rows from a collection endpoint.</summary>
public sealed record PagedListResponse<T>(IReadOnlyList<T> Items, int Page, int PageSize, bool HasMore);

public readonly record struct PageRequest(int Page, int PageSize)
{
    public int Offset => (Page - 1) * PageSize;

    public static PageRequest Create(int? page, int? pageSize, int defaultPageSize = 25)
    {
        var size = Math.Clamp(pageSize.GetValueOrDefault(defaultPageSize), 1, 100);
        var maxPage = int.MaxValue / size;
        return new(Math.Clamp(page.GetValueOrDefault(1), 1, maxPage), size);
    }

    public PagedListResponse<T> CreateResponse<T>(IReadOnlyCollection<T> rows) =>
        new(rows.Take(PageSize).ToArray(), Page, PageSize, rows.Count > PageSize);
}
