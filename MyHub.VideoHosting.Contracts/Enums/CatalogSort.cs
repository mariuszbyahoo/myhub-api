namespace MyHub.VideoHosting.Contracts.Enums
{
    /// <summary>
    /// Order of the catalog list (GET /Blobs/films?sort=, KAN-164). Every order ends with the same stable tiebreak,
    /// CreatedOn DESC then Id ASC, so paging is deterministic.
    /// </summary>
    public enum CatalogSort
    {
        /// <summary>CreatedOn DESC, Id. The default, and the order the list had before the parameter existed.</summary>
        Newest = 0,
        /// <summary>ViewCount DESC, CreatedOn DESC, Id.</summary>
        Views = 1,
        /// <summary>LikeCount DESC, CreatedOn DESC, Id.</summary>
        Likes = 2,
    }
}
