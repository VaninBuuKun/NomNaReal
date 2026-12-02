using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using NomNa.Application.Common.Interfaces;
using NomNa.Application.Common.Models;
using NomNa.Shared.Observability;

namespace NomNa.Infrastructure.Services;

public class UserProfileCache : IUserProfileCache
{
    private readonly IMemoryCache _cache;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ICacheInvalidationBus _invalidationBus;
    private static readonly TimeSpan DefaultSlidingExpiration = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan DefaultAbsoluteExpiration = TimeSpan.FromHours(1);

    public UserProfileCache(
        IMemoryCache cache,
        IServiceScopeFactory scopeFactory,
        ICacheInvalidationBus invalidationBus)
    {
        _cache = cache;
        _scopeFactory = scopeFactory;
        _invalidationBus = invalidationBus;
    }

    public ValueTask<UserProfileDto?> GetAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var cacheKey = GetCacheKey(userId);

        // PERF-08: Zero-allocation synchronous return on cache hit (>99% of requests)
        if (_cache.TryGetValue<UserProfileDto>(cacheKey, out var cached) && cached != null)
        {
            NomNaTelemetry.RecordCacheLookup("user_profile", isHit: true);
            return new ValueTask<UserProfileDto?>(cached);
        }

        NomNaTelemetry.RecordCacheLookup("user_profile", isHit: false);
        return new ValueTask<UserProfileDto?>(FetchAndCacheAsync(userId, cacheKey, cancellationToken));
    }

    private async Task<UserProfileDto?> FetchAndCacheAsync(Guid userId, string cacheKey, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();

        var user = await context.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new UserProfileDto(
                u.Id,
                u.DisplayName,
                u.UserName ?? string.Empty,
                u.AvatarUrl
            ))
            .FirstOrDefaultAsync(cancellationToken);

        if (user != null)
        {
            Set(user);
        }

        return user;
    }

    public void Invalidate(Guid userId)
    {
        InvalidateLocal(userId);
        _ = _invalidationBus.PublishInvalidationAsync(new CacheInvalidationMessage(CacheInvalidationScope.UserProfile, userId));
    }

    public void InvalidateLocal(Guid userId)
    {
        _cache.Remove(GetCacheKey(userId));
    }

    public void Set(UserProfileDto profile)
    {
        var cacheKey = GetCacheKey(profile.Id);
        var options = new MemoryCacheEntryOptions
        {
            SlidingExpiration = DefaultSlidingExpiration,
            AbsoluteExpirationRelativeToNow = DefaultAbsoluteExpiration
        };
        _cache.Set(cacheKey, profile, options);
    }

    private static string GetCacheKey(Guid userId) => $"user_profile_{userId}";
}
