using Microsoft.Data.Sqlite;

namespace LabelPrintCounter.Windows.Persistence;

public sealed class SqliteConnectionFactory
{
    public string DatabasePath { get; }
    public string ConnectionString { get; }

    public SqliteConnectionFactory(string databasePath)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            ForeignKeys = true,
            Pooling = true,
            DefaultTimeout = 10,
        }.ToString();
    }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        // WAL + synchronous=NORMAL：监控写入是高频小事务，FULL 每次提交都 fsync，生产环境 5 万张/天
        // 时会把磁盘/OneDrive 同步拖满并造成界面卡顿；NORMAL 在断电时最多丢失最后一个事务，不会损坏数据库。
        // 业务数据以终态化写入为准，活动任务每秒只落一次盘，因此采用 NORMAL 是安全且必要的性能取舍。
        command.CommandText = "PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-16000;";
        command.ExecuteNonQuery();
        return connection;
    }
}
