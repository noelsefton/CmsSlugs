namespace CmsSlugs.MsSql
{
    /// <summary>Options for <see cref="SqlServerSlugStore"/>.</summary>
    public sealed class SqlServerSlugStoreOptions
    {
        public string ConnectionString { get; set; } = string.Empty;
        public string TableName { get; set; } = "dbo.CmsSlugsEntries";
    }
}
