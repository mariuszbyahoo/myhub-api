namespace MyHub.VideoHosting.DTOs.OAuth
{
    /// <summary>Order of the admin users list (<c>GET /Users?sort=</c>).</summary>
    public enum UsersSort
    {
        /// <summary>By e-mail, the order the list always had. Query value: empty or <c>email</c>.</summary>
        Email = 0,
        /// <summary>Registration date, oldest first; unknown dates last. Query value: <c>registered_asc</c>.</summary>
        RegisteredOldestFirst = 1,
        /// <summary>Registration date, newest first; unknown dates last. Query value: <c>registered_desc</c>.</summary>
        RegisteredNewestFirst = 2,
    }

    public static class UsersSortQuery
    {
        /// <summary>
        /// Reads the <c>sort</c> query value: null, empty or blank means <see cref="UsersSort.Email"/>; <c>email</c>,
        /// <c>registered_asc</c> and <c>registered_desc</c> are matched without regard to case or surrounding blanks.
        /// Anything else is refused (false).
        /// </summary>
        public static bool TryParse(string? value, out UsersSort sort)
        {
            sort = UsersSort.Email;
            switch (value?.Trim().ToLowerInvariant())
            {
                case null or "" or "email":
                    return true;
                case "registered_asc":
                    sort = UsersSort.RegisteredOldestFirst;
                    return true;
                case "registered_desc":
                    sort = UsersSort.RegisteredNewestFirst;
                    return true;
                default:
                    return false;
            }
        }
    }
}
