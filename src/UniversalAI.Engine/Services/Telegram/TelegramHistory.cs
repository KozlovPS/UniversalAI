using Microsoft.Data.Sqlite;
using UniversalAI.Core;

namespace UniversalAI.Services.Telegram;

public sealed record PendingReply(long Chat, int Message, long Update);

/// <summary>Separate bot database. The polling cursor and acceptance of a generation commit together.</summary>
public sealed class TelegramHistory(string path)
{
    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        connection.Open();
        return connection;
    }

    private void Write(string sql, params (string Key, object Value)[] parameters)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        foreach (var (key, value) in parameters) cmd.Parameters.AddWithValue(key, value);
        cmd.ExecuteNonQuery();
        transaction.Commit();
    }

    public void Initialize() => Write("""
        CREATE TABLE IF NOT EXISTS cursor (id INTEGER PRIMARY KEY, next INTEGER, updated INTEGER);
        CREATE TABLE IF NOT EXISTS pending (slot INTEGER PRIMARY KEY, chat INTEGER, message INTEGER, update_id INTEGER);
        CREATE TABLE IF NOT EXISTS turns (chat INTEGER, update_id INTEGER, question TEXT, answer TEXT, UNIQUE(chat,update_id));
        """);

    private const string SetCursor = "INSERT OR REPLACE INTO cursor VALUES(1,$next,unixepoch());";
    public void Ack(long id) => Write(SetCursor, ("$next", id + 1));
    public void Begin(PendingReply p) => Write("INSERT INTO pending VALUES(1,$chat,$message,$id);" + SetCursor,
        ("$chat", p.Chat), ("$message", p.Message), ("$id", p.Update), ("$next", p.Update + 1));
    public void Finish() => Write("DELETE FROM pending WHERE slot=1");
    public void Commit(PendingReply p, string question, string answer) => Write("""
        INSERT INTO turns VALUES($chat,$id,$question,$answer);
        DELETE FROM pending WHERE slot=1;
        """, ("$chat", p.Chat), ("$id", p.Update), ("$question", question), ("$answer", answer));
    public void Reset(long chat) => Write("DELETE FROM turns WHERE chat=$chat", ("$chat", chat));

    public long Cursor()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT next FROM cursor WHERE updated > unixepoch()-604800";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public PendingReply? Pending()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT chat,message,update_id FROM pending";
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new(reader.GetInt64(0), reader.GetInt32(1), reader.GetInt64(2)) : null;
    }

    public List<ChatMessage> Messages(long chat, string question)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT question,answer FROM turns WHERE chat=$chat ORDER BY rowid";
        cmd.Parameters.AddWithValue("$chat", chat);
        using var reader = cmd.ExecuteReader();
        List<ChatMessage> messages = [new() { Role = "system", Content = "Отвечай на языке собеседника." }];
        while (reader.Read())
        {
            messages.Add(new() { Role = "user", Content = reader.GetString(0) });
            messages.Add(new() { Role = "assistant", Content = reader.GetString(1) });
        }
        messages.Add(new() { Role = "user", Content = question });
        return messages;
    }
}
