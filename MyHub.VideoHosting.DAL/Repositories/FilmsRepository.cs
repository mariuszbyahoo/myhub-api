using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using Microsoft.EntityFrameworkCore;
using MyHub.VideoHosting.DTOs.Films;

namespace MyHub.VideoHosting.DAL.Repositories
{
    public class FilmsRepository : IFilmsRepository
    {
        private readonly AppDbContext _context;

        public FilmsRepository(AppDbContext context) 
        {
            _context = context;
        }

        public Task<VideoMetadataDto> GetVideoMetadata(Guid Id) => GetVideoMetadata(Id, viewerUserId: null);

        public async Task<VideoMetadataDto> GetVideoMetadata(Guid Id, string? viewerUserId)
        {
            var response = await _context.VideosMetadata.Where(v => v.Id.Equals(Id)).FirstOrDefaultAsync();
            // Missing film -> null (the DTO contract; every caller null-checks). Previously this threw a
            // NullReferenceException -> 500 on a bad id (hit by /blobs/getMetadata and DeoVR launch).
            if (response == null) return null;

            var result = new VideoMetadataDto(response.Id, response.Name, response.Description, response.Length, response.ThumbnailName, response.BlobUrl, response.CreatedOn);
            result.CollectionId = response.CollectionId;
            result.IsPublic = response.IsPublic;
            result.IncludedInSubscription = response.IncludedInSubscription;
            result.FreeForRegistered = response.FreeForRegistered;
            result.CommentsEnabled = response.CommentsEnabled;
            result.JobId = response.JobId;
            result.DurationSeconds = response.DurationSeconds;
            result.ViewCount = response.ViewCount;
            result.LikeCount = response.LikeCount;
            result.Is3d = response.Is3d;
            result.StereoMode = response.StereoMode;
            result.ScreenType = response.ScreenType;
            var price = await _context.ContentPrices.AsNoTracking()
                .Where(cp => cp.Active && cp.TargetType == ContentTargetType.Video && cp.TargetId == Id)
                .Select(cp => new { cp.UnitAmount, cp.Currency }).FirstOrDefaultAsync();
            result.HasOneTimePrice = price != null;
            result.OneTimePrice = (price != null && price.UnitAmount.HasValue)
                ? new OneTimePriceInfo { Amount = price.UnitAmount.Value, Currency = price.Currency } : null;
            // Authoritative promo flag, derived from AboutPromoVideos membership (never a stored column), so
            // the SPA mirrors the server on the /films/{id} detail surface instead of recomputing.
            result.IsAboutPromo = await _context.AboutPromoVideos.AnyAsync(a => a.VideosMetadataId == Id);
            // Per-user fields (KAN-164): one query, authenticated viewer only; anonymous keeps false/false/null.
            await ViewerEngagement.StampAsync(_context, new[] { result }, viewerUserId);
            return result;
        }

        public async Task<FilmsPaginatedResultDto> GetFilmsPaginatedResult(string search, int pageNumber, int pageSize, bool marketingOnly = false,
            CatalogSort sort = CatalogSort.Newest, string? viewerUserId = null)
        {
            // Promo/marketing membership is derived by EXISTS on AboutPromoVideos, never a stored flag.
            // Normal library: anti-join (promo films live on /about, hidden here). Marketing set: the INVERSE
            // — ONLY promo films (the admin-only "Marketing" row). Same pool the /about carousel consumes.
            IQueryable<DAL.DAOs.VideoMetadata> query = marketingOnly
                ? _context.VideosMetadata.Where(v => _context.AboutPromoVideos.Any(a => a.VideosMetadataId == v.Id))
                : _context.VideosMetadata.Where(v => !_context.AboutPromoVideos.Any(a => a.VideosMetadataId == v.Id));
            if (!string.IsNullOrEmpty(search))
            {
                query = query.Where(v => v.Name.ToLower().Contains(search.ToLower()));
            }

            // KAN-164: every order ends with the same stable tiebreak (CreatedOn DESC, Id), so paging never
            // duplicates or skips a film when several share a count or an upload time. Newest is the order the
            // list always had (CreatedOn DESC); Id only settles exact ties.
            query = sort switch
            {
                CatalogSort.Views => query.OrderByDescending(v => v.ViewCount).ThenByDescending(v => v.CreatedOn).ThenBy(v => v.Id),
                CatalogSort.Likes => query.OrderByDescending(v => v.LikeCount).ThenByDescending(v => v.CreatedOn).ThenBy(v => v.Id),
                _ => query.OrderByDescending(v => v.CreatedOn).ThenBy(v => v.Id),
            };

            // Paginate the results
            int totalVideos = await query.CountAsync();
            var paginatedVideos = await query.Skip((pageNumber - 1) * pageSize).Take(pageSize).ToListAsync();

            // One batched query for the active one-time price (amount+currency) of these videos.
            // Plus, for an authenticated viewer only, one batched query for likedByMe / inWatchlist / progressSeconds.
            var filmTiles = await FilmTileMapper.ToTilesAsync(_context, paginatedVideos, viewerUserId);

            var result = new FilmsPaginatedResultDto()
            {
                Films = filmTiles,
                CurrentPage = pageNumber,
                TotalPages = (int)Math.Ceiling((double)totalVideos / pageSize),
                HasMore = pageNumber * pageSize < totalVideos
            };
            return result;
        }

        public async Task<List<FilmTileDto>?> GetRelatedAsync(Guid videoId, int take, string? viewerUserId = null)
        {
            // Unknown id -> null (the controller answers 404). Only the collection id is needed from the source.
            var source = await _context.VideosMetadata.AsNoTracking()
                .Where(v => v.Id == videoId)
                .Select(v => new { v.CollectionId })
                .FirstOrDefaultAsync();
            if (source == null) return null;

            // Rule v1 (KAN-163): the catalog's own candidate set (promo/marketing films anti-joined OUT, exactly as
            // GetFilmsPaginatedResult), minus the video itself. Gated videos stay in: the tile flags say whether the
            // viewer can play them, the same as the catalog.
            var query = _context.VideosMetadata.AsNoTracking()
                .Where(v => v.Id != videoId)
                .Where(v => !_context.AboutPromoVideos.Any(a => a.VideosMetadataId == v.Id));

            // Same collection first, then the rest of the catalog; both groups most viewed first, with the catalog's
            // stable tiebreak (CreatedOn DESC, Id). One ORDER BY = one query, and the fill never repeats a video.
            // NULL CollectionId is the "default collection", not a real grouping, so it gets no same-collection boost.
            IOrderedQueryable<DAL.DAOs.VideoMetadata> ordered;
            if (source.CollectionId is Guid collectionId)
                ordered = query.OrderBy(v => v.CollectionId == collectionId ? 0 : 1).ThenByDescending(v => v.ViewCount);
            else
                ordered = query.OrderByDescending(v => v.ViewCount);

            var videos = await ordered
                .ThenByDescending(v => v.CreatedOn).ThenBy(v => v.Id)
                .Take(take)
                .ToListAsync();

            return await FilmTileMapper.ToTilesAsync(_context, videos, viewerUserId);
        }

        public async Task<DTOs.Films.VideoMetadataDto> SaveVideoMetadata(DTOs.Films.VideoMetadataDto metadata)
        {
            var dao = new DAL.DAOs.VideoMetadata() {
                Id = metadata.Id, BlobUrl = metadata.BlobUrl, CreatedOn = metadata.CreatedOn, Description = metadata.Description,
                Length = metadata.Length, Name = metadata.Name, ThumbnailName = metadata.ThumbnailName,
                IsPublic = metadata.IsPublic, IncludedInSubscription = metadata.IncludedInSubscription };
            _context.VideosMetadata.Add(dao);
            _context.SaveChanges();
            var result = new VideoMetadataDto(dao.Id, dao.Name, dao.Description, dao.Length, dao.ThumbnailName, dao.BlobUrl, dao.CreatedOn);
            return result;
        }

        public async Task<DTOs.Films.VideoMetadataDto> EditVideoMetadata(DTOs.Films.VideoMetadataDto metadata)
        {
            // Find the video metadata by ID.
            var videoMetadataToUpdate = await _context.VideosMetadata.FindAsync(metadata.Id);

            // NULL means "no such row" -> the controller maps it to 404. It must NOT mean "nothing changed":
            // when the submitted Name+Description already match the stored values, EF tracks zero modified
            // entries and SaveChanges returns 0. Gating the success on (rows > 0) turned that idempotent no-op
            // into a spurious 404 (the row exists -> GET/getMetadata still returns 200), which is BUG-EDITMETADATA-404.
            if (videoMetadataToUpdate == null) return null;

            // Name + Description ONLY. The access flags (IsPublic, IncludedInSubscription, FreeForRegistered) and price are
            // mutated solely by the access service (PUT /Films/{id}/access) — never here.
            videoMetadataToUpdate.Name = metadata.Name;
            videoMetadataToUpdate.Description = metadata.Description;

            // Persist. 0 affected rows == success (the row is already up to date), not a failure.
            await _context.SaveChangesAsync();
            return metadata;
        }

        public async Task<bool> SetAccessFlags(Guid videoId, bool isPublic, bool includedInSubscription, bool? freeForRegistered = null)
        {
            var v = await _context.VideosMetadata.FindAsync(videoId);
            if (v == null) return false;
            v.IsPublic = isPublic;
            v.IncludedInSubscription = includedInSubscription;
            if (freeForRegistered.HasValue) v.FreeForRegistered = freeForRegistered.Value;
            await _context.SaveChangesAsync();
            return true;
        }

        /// <summary>Admin: flip the per-video comments switch. Deliberately separate from SetAccessFlags —
        /// commenting is not an access state, and mixing them would let a comments toggle rewrite the
        /// access invariant.</summary>
        public async Task<bool> SetCommentsEnabled(Guid videoId, bool enabled)
        {
            var v = await _context.VideosMetadata.FindAsync(videoId);
            if (v == null) return false;
            v.CommentsEnabled = enabled;
            await _context.SaveChangesAsync();
            return true;
        }

        public async Task DeleteVideoMetadata(Guid Id)
        {
            // Fetch the video metadata from the database
            var videoMetadata = await _context.VideosMetadata.Where(v => v.Id.Equals(Id)).FirstOrDefaultAsync();
            if (videoMetadata != null)
            {
                // Delete the video metadata from the database
                _context.VideosMetadata.Remove(videoMetadata);
                _context.SaveChanges();
            }
        }
    }
}
