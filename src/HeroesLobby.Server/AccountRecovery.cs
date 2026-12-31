using System.Security.Cryptography;
using HeroesLobby.Contracts;
using Microsoft.Data.Sqlite;

namespace HeroesLobby.Server;

public sealed record ChangePassword(string Name, string CurrentPassword, string NewPassword);
public sealed record RecoverPassword(string Name, string RecoveryCode, string NewPassword);
public sealed record RecoveryCode(string Code);

public sealed partial class LobbyStore
{
    // Generating a new code invalidates the old one. A password change or reset
    // consumes the code and signs out all machines without changing the seat ID.
    public async Task<RecoveryCode> NewRecoveryCode(AccountRequest request)
    {
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        await AccountUpdate(request.Name, request.Password, null, null, code);
        return new(code);
    }

    public Task ChangePassword(ChangePassword request) =>
        AccountUpdate(request.Name, request.CurrentPassword, null, AccountPassword(request.NewPassword), null);

    public Task RecoverPassword(RecoverPassword request) =>
        AccountUpdate(request.Name, null, request.RecoveryCode?.Trim() ?? "", AccountPassword(request.NewPassword), null);

    private async Task AccountUpdate(string name, string? current, string? recovery, string? replacement, string? newCode)
    {
        name = AccountName(name);
        var denied = new LobbyError(401, "The account name, password or recovery code is incorrect.");
        if (recovery is null ? current is null or { Length: > 128 } : recovery.Length != 48) throw denied;
        using var db = Open();
        using var lookup = db.CreateCommand();
        lookup.CommandText = "SELECT id,password_hash FROM players WHERE account=$name AND password_hash IS NOT NULL";
        lookup.Parameters.AddWithValue("$name", name);
        string id, hash;
        using (var reader = lookup.ExecuteReader())
        {
            if (!reader.Read()) throw denied;
            id = reader.GetString(0); hash = reader.GetString(1);
        }
        if (recovery is null && !VerifyPassword(current!, hash)) throw denied;
        var password = replacement is null ? null : HashPassword(replacement);
        await writeGate.WaitAsync();
        try
        {
            using var tx = db.BeginTransaction();
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$old", hash);
            command.CommandText = "SELECT 1 FROM players WHERE id=$id AND password_hash=$old";
            if (command.ExecuteScalar() is null) throw denied;
            if (newCode != null)
            {
                command.CommandText = "INSERT OR REPLACE INTO recovery(player_id,code_hash) VALUES ($id,$code)";
                command.Parameters.AddWithValue("$code", TokenHash(newCode));
                command.ExecuteNonQuery();
            }
            else
            {
                command.CommandText = "DELETE FROM recovery WHERE player_id=$id";
                if (recovery != null)
                {
                    command.CommandText += " AND code_hash=$code";
                    command.Parameters.AddWithValue("$code", TokenHash(recovery));
                }
                if (command.ExecuteNonQuery() != 1 && recovery != null) throw denied;
                command.CommandText = "UPDATE players SET password_hash=$password WHERE id=$id; DELETE FROM tokens WHERE player_id=$id";
                command.Parameters.AddWithValue("$password", password!);
                command.ExecuteNonQuery();
            }
            tx.Commit();
        }
        finally { writeGate.Release(); }
    }
}
