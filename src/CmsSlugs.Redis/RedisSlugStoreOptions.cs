namespace CmsSlugs.Redis
{
    /// <summary>Options for <see cref="RedisSlugStore"/>.</summary>
    public sealed class RedisSlugStoreOptions
    {
        /// <summary>Key namespace prefix for all CmsSlugs keys.</summary>
        public string KeyPrefix { get; set; } = "slug:";
    }
}
