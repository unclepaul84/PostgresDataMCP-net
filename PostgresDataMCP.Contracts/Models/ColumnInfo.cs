namespace PostgresDataMCP.Models
{
    /// <summary>
    /// Represents information about a database column
    /// </summary>
    public class ColumnInfo
    {
        public string Name { get; set; } = string.Empty;
        public string DataType { get; set; } = string.Empty;
        public string IsNullable { get; set; } = string.Empty;
        public string ColumnKey { get; set; } = string.Empty;
        public string Comment { get; set; } = string.Empty;
        public string DatabaseType { get; set; } = string.Empty;
        public int PrimaryKeyOrder { get; set; }
        public bool HasDefault { get; set; }
        public bool IsIdentity { get; set; }
        public bool IsIdentityAlways { get; set; }
        public bool IsGenerated { get; set; }
        public int ArrayDimensions { get; set; }
    }
}
