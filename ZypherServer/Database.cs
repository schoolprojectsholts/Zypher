using System;
using System.Threading.Tasks;
using MySqlConnector;

namespace ZypherServer
{
    // Everything about talking to MySQL / MariaDB in one class:
    // the login (from secrets.txt), opening a connection, running a command, and small helpers.
    // Every other part of the server asks THIS class for a connection: Database.OpenAsync().
    internal static class Database
    {
        private const string Host = "localhost";
        private const int Port = 3306;
        private const string Name = "zypher";

        private static string userName = "";
        private static string password = "";

        // The MySQL user the server connects as (shown at start-up).
        public static string UserName
        {
            get { return userName; }
        }

        // Called once at start-up with the login from secrets.txt (DbUser, DbPassword).
        // There is NO default login: an empty user or password returns false, and the server stops
        // (a missing setting must never quietly turn into "root with no password").
        public static bool Configure(string user, string pass)
        {
            if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass))
                return false;
            userName = user;
            password = pass;
            return true;
        }

        // Builds the MySQL connection text. MySqlConnectionStringBuilder takes care of special
        // characters (a password with ';' in it would break a string we glued together ourselves).
        private static string ConnectionText(bool withDatabase)
        {
            MySqlConnectionStringBuilder builder = new MySqlConnectionStringBuilder();
            builder.Server = Host;
            builder.Port = Port;
            builder.UserID = userName;
            builder.Password = password;
            // While a transaction is open on a connection, every command on that connection belongs to it
            // (so helper methods don't need the transaction passed to them).
            builder.IgnoreCommandTransaction = true;
            if (withDatabase)
                builder.Database = Name;
            return builder.ConnectionString;
        }

        // Creates the zypher database itself if it doesn't exist yet (the tables are created by the server parts).
        public static async Task CreateDatabaseIfMissingAsync()
        {
            using (MySqlConnection serverConn = new MySqlConnection(ConnectionText(false)))
            {
                await serverConn.OpenAsync();
                await RunSqlAsync(serverConn, "CREATE DATABASE IF NOT EXISTS " + Name + " CHARACTER SET utf8mb4;");
            }
        }

        // Opens a new connection to the zypher database. The caller closes it (using).
        public static async Task<MySqlConnection> OpenAsync()
        {
            MySqlConnection conn = new MySqlConnection(ConnectionText(true));
            await conn.OpenAsync();
            return conn;
        }

        // Runs an SQL command that returns nothing (CREATE, ALTER...).
        public static async Task RunSqlAsync(MySqlConnection conn, string sql)
        {
            using (MySqlCommand cmd = new MySqlCommand(sql, conn))
            {
                await cmd.ExecuteNonQueryAsync();
            }
        }

        // Adds a column to a table that was created by an older version of the server.
        // ("ADD COLUMN IF NOT EXISTS" works only in MariaDB, not in MySQL, so we first ask the database
        // itself - in information_schema - whether the column is already there. This works in both.)
        // Returns true if the column was added now (false = it was already there).
        public static async Task<bool> AddColumnIfMissingAsync(MySqlConnection conn, string table, string column, string definition)
        {
            using (MySqlCommand check = new MySqlCommand(
                "SELECT COUNT(*) FROM information_schema.COLUMNS " +
                "WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @t AND COLUMN_NAME = @c;", conn))
            {
                check.Parameters.AddWithValue("@t", table);
                check.Parameters.AddWithValue("@c", column);
                int found = Convert.ToInt32(await check.ExecuteScalarAsync());
                if (found > 0)
                    return false;   // already there
            }

            // The names come only from our own code (never from an app), so building the SQL is safe here.
            await RunSqlAsync(conn, "ALTER TABLE " + table + " ADD COLUMN " + column + " " + definition + ";");
            Console.WriteLine("[DB] Added the column " + table + "." + column);
            return true;
        }

        // A value read from the database as text, or null if it is empty (NULL).
        public static string AsText(object value)
        {
            if (value == null || value == DBNull.Value)
                return null;
            return value.ToString();
        }

        // A C# null must be written to the database as DBNull.Value.
        public static object ToDb(string value)
        {
            if (value == null)
                return DBNull.Value;
            return value;
        }
    }
}
