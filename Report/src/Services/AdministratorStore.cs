using System.Data;
using System.Data.OleDb;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;

namespace Report.Web.Services;

public sealed class AdministratorStore(
    IWebHostEnvironment environment,
    IPasswordHasher<string> passwordHasher)
{
    private readonly string connectionString = new OleDbConnectionStringBuilder
    {
        Provider = "Microsoft.ACE.OLEDB.12.0",
        DataSource = Path.Combine(environment.ContentRootPath, "App_Data", "users.accdb"),
        PersistSecurityInfo = false
    }.ConnectionString;
    private readonly SemaphoreSlim writeGate = new(1, 1);

    public AdministratorRecord? FindByUserId(string userId)
    {
        using var connection = Open();
        using var command = new OleDbCommand("SELECT Id, UserId, UserName, UserRole, Description, CreatedAtUtc, UpdatedAtUtc, UserAuthType FROM Users WHERE LCase(UserId) = LCase(?)", connection);
        Add(command, userId);
        using var reader = command.ExecuteReader();
        return reader is not null && reader.Read() ? Read(reader) : null;
    }

    public bool VerifyLocalPassword(string userId, string password)
    {
        if (string.IsNullOrEmpty(password)) return false;

        string? stored;
        using (var connection = Open())
        using (var command = new OleDbCommand(
            "SELECT UserPassword FROM Users WHERE LCase(UserId) = LCase(?) AND UserAuthType = 'local'",
            connection))
        {
            Add(command, userId);
            stored = command.ExecuteScalar() as string;
        }
        if (stored is null) return false;

        PasswordVerificationResult result;
        try { result = passwordHasher.VerifyHashedPassword(userId, stored, password); }
        catch (FormatException) { result = PasswordVerificationResult.Failed; }
        return result != PasswordVerificationResult.Failed;
    }

    public async Task ChangeLocalPasswordAsync(string userId, string? currentPassword, string? newPassword,
        string? confirmation, CancellationToken cancellationToken = default)
    {
        LocalPasswordPolicy.Validate(newPassword, confirmation);
        await writeGate.WaitAsync(cancellationToken);
        try
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            string stored;
            string canonicalUserId;
            using (var lookup = new OleDbCommand(
                "SELECT UserId, UserPassword, UserRole, UserAuthType FROM Users WHERE LCase(UserId) = LCase(?)", connection, transaction))
            {
                Add(lookup, userId);
                using var reader = lookup.ExecuteReader();
                if (reader is null || !reader.Read() || reader.GetString(3) != "local"
                    || !AdministratorRoles.IsValid(reader.GetString(2)))
                    throw new UnauthorizedAccessException();
                canonicalUserId = reader.GetString(0);
                stored = reader.GetString(1);
            }
            var verified = PasswordVerificationResult.Failed;
            if (!string.IsNullOrEmpty(currentPassword))
            {
                try { verified = passwordHasher.VerifyHashedPassword(canonicalUserId, stored, currentPassword); }
                catch (FormatException) { }
            }
            if (verified == PasswordVerificationResult.Failed)
                throw new InvalidDataException("目前密碼不正確。");
            using var update = new OleDbCommand(
                "UPDATE Users SET UserPassword = ?, UpdatedAtUtc = ? WHERE LCase(UserId) = LCase(?) AND UserAuthType = 'local' AND UserPassword = ?",
                connection, transaction);
            Add(update, HashPassword(canonicalUserId, newPassword!));
            Add(update, DateTime.UtcNow);
            Add(update, canonicalUserId);
            Add(update, stored);
            if (update.ExecuteNonQuery() != 1)
                throw new AdministratorConflictException("帳號資料已變更，請重新登入後再試。");
            transaction.Commit();
        }
        finally { writeGate.Release(); }
    }

    public AdministratorRecord? FindById(int id)
    {
        using var connection = Open();
        using var command = new OleDbCommand("SELECT Id, UserId, UserName, UserRole, Description, CreatedAtUtc, UpdatedAtUtc, UserAuthType FROM Users WHERE Id = ?", connection);
        Add(command, id);
        using var reader = command.ExecuteReader();
        return reader is not null && reader.Read() ? Read(reader) : null;
    }

    public AdministratorPage Search(string? term, string? role, int page, int pageSize = 50)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 50);
        var where = new List<string>();
        var values = new List<object>();
        if (!string.IsNullOrWhiteSpace(term))
        {
            where.Add("(UserId LIKE ? OR UserName LIKE ?)");
            values.Add($"%{term.Trim()}%"); values.Add($"%{term.Trim()}%");
        }
        if (AdministratorRoles.IsValid(role)) { where.Add("UserRole = ?"); values.Add(role!); }
        var clause = where.Count == 0 ? "" : " WHERE " + string.Join(" AND ", where);
        using var connection = Open();
        using var count = new OleDbCommand("SELECT COUNT(*) FROM Users" + clause, connection);
        foreach (var value in values) Add(count, value);
        var total = Convert.ToInt32(count.ExecuteScalar());
        var start = (page - 1) * pageSize;
        var sql = $"SELECT Id, UserId, UserName, UserRole, Description, CreatedAtUtc, UpdatedAtUtc, UserAuthType FROM Users{clause} ORDER BY UserId, Id";
        using var command = new OleDbCommand(sql, connection);
        foreach (var value in values) Add(command, value);
        var items = new List<AdministratorRecord>();
        using var reader = command.ExecuteReader();
        var index = 0;
        while (reader is not null && reader.Read())
        {
            if (index >= start && items.Count < pageSize) items.Add(Read(reader));
            index++;
        }
        if (start >= total && total > 0 && page > 1) return Search(term, role, Math.Max(1, (total - 1) / pageSize + 1), pageSize);
        return new(items, total, page, pageSize);
    }

    public int CountSuperAdministrators(OleDbConnection? existing = null, OleDbTransaction? transaction = null)
    {
        var owns = existing is null;
        using var connection = owns ? Open() : null;
        using var command = new OleDbCommand("SELECT COUNT(*) FROM Users WHERE UserRole = ?", existing ?? connection, transaction);
        Add(command, AdministratorRoles.SuperAdministrator);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public async Task<AdministratorRecord> AddAsync(AdministratorInput input, CancellationToken cancellationToken = default)
    {
        AdministratorAuthentication.Validate(input, passwordRequired: input.UserAuthType == "local");
        await writeGate.WaitAsync(cancellationToken);
        try
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            using (var duplicate = new OleDbCommand("SELECT COUNT(*) FROM Users WHERE LCase(UserId) = LCase(?)", connection, transaction))
            { Add(duplicate, input.UserId); if (Convert.ToInt32(duplicate.ExecuteScalar()) > 0) throw new InvalidDataException("此帳號已存在。"); }
            var now = DateTime.UtcNow;
            using (var command = new OleDbCommand("INSERT INTO Users (UserId, UserName, UserRole, Description, CreatedAtUtc, UpdatedAtUtc, UserPassword, UserAuthType) VALUES (?, ?, ?, ?, ?, ?, ?, ?)", connection, transaction))
            {
                Add(command, input.UserId); Add(command, input.UserName); Add(command, input.UserRole); Add(command, input.Description); Add(command, now); Add(command, now);
                // POP3 never uses or stores the supplied password. Local passwords are hashed without trimming.
                var initialPassword = input.UserAuthType == "local" ? input.Password!
                    : Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                Add(command, HashPassword(input.UserId, initialPassword));
                Add(command, input.UserAuthType);
                command.ExecuteNonQuery();
            }
            transaction.Commit();
            return FindByUserId(input.UserId)!;
        }
        finally { writeGate.Release(); }
    }

    public async Task<AdministratorRecord> UpdateAsync(int id, AdministratorInput input, DateTime originalUpdatedAtUtc, CancellationToken cancellationToken = default)
    {
        await writeGate.WaitAsync(cancellationToken);
        try
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            var current = ReadById(connection, transaction, id) ?? throw new InvalidDataException("管理員帳號不存在或已被刪除。");
            AdministratorAuthentication.Validate(input,
                passwordRequired: input.UserAuthType == "local" && current.UserAuthType != "local");
            if (current.UpdatedAtUtc != originalUpdatedAtUtc) throw new AdministratorConflictException("資料已由其他人修改，請重新整理後再試。");
            if (current.UserRole == AdministratorRoles.SuperAdministrator && input.UserRole != AdministratorRoles.SuperAdministrator
                && CountSuperAdministrators(connection, transaction) <= 1) throw new InvalidDataException("至少必須保留一位超級管理員。");
            var now = DateTime.UtcNow;
            var changesPassword = input.UserAuthType == "local" && !string.IsNullOrEmpty(input.Password);
            var sql = changesPassword
                ? "UPDATE Users SET UserName = ?, UserRole = ?, Description = ?, UserAuthType = ?, UserPassword = ?, UpdatedAtUtc = ? WHERE Id = ?"
                : "UPDATE Users SET UserName = ?, UserRole = ?, Description = ?, UserAuthType = ?, UpdatedAtUtc = ? WHERE Id = ?";
            using var command = new OleDbCommand(sql, connection, transaction);
            Add(command, input.UserName); Add(command, input.UserRole); Add(command, input.Description); Add(command, input.UserAuthType);
            if (changesPassword) Add(command, HashPassword(input.UserId, input.Password!));
            Add(command, now); Add(command, id);
            if (command.ExecuteNonQuery() != 1) throw new AdministratorConflictException("更新失敗，請重新整理後再試。");
            transaction.Commit();
            return FindById(id)!;
        }
        finally { writeGate.Release(); }
    }

    public async Task DeleteAsync(int id, DateTime originalUpdatedAtUtc, CancellationToken cancellationToken = default)
    {
        await writeGate.WaitAsync(cancellationToken);
        try
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            var current = ReadById(connection, transaction, id) ?? throw new InvalidDataException("管理員帳號不存在或已被刪除。");
            if (current.UpdatedAtUtc != originalUpdatedAtUtc) throw new AdministratorConflictException("資料已由其他人修改，請重新整理後再試。");
            if (current.UserRole == AdministratorRoles.SuperAdministrator && CountSuperAdministrators(connection, transaction) <= 1)
                throw new InvalidDataException("至少必須保留一位超級管理員。");
            using var command = new OleDbCommand("DELETE FROM Users WHERE Id = ?", connection, transaction);
            Add(command, id);
            if (command.ExecuteNonQuery() != 1) throw new AdministratorConflictException("刪除失敗，請重新整理後再試。");
            transaction.Commit();
        }
        finally { writeGate.Release(); }
    }

    private OleDbConnection Open() { var connection = new OleDbConnection(connectionString); connection.Open(); return connection; }
    private static void Add(OleDbCommand command, object value) => command.Parameters.Add(new OleDbParameter { OleDbType = TypeOf(value), Value = value });
    private static OleDbType TypeOf(object value) => value switch { int => OleDbType.Integer, DateTime => OleDbType.Date, _ => OleDbType.VarWChar };
    private static AdministratorRecord? ReadById(OleDbConnection connection, OleDbTransaction transaction, int id)
    {
        using var command = new OleDbCommand("SELECT Id, UserId, UserName, UserRole, Description, CreatedAtUtc, UpdatedAtUtc, UserAuthType FROM Users WHERE Id = ?", connection, transaction);
        Add(command, id); using var reader = command.ExecuteReader(); return reader is not null && reader.Read() ? Read(reader) : null;
    }
    private static AdministratorRecord Read(OleDbDataReader reader) => new(
        reader.GetInt32(0), reader.GetString(1), reader.IsDBNull(2) ? "" : reader.GetString(2), reader.GetString(3),
        reader.IsDBNull(4) ? "" : reader.GetString(4), DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc), DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc),
        reader.IsDBNull(7) ? "pop3" : reader.GetString(7));

    private string HashPassword(string userId, string password) =>
        passwordHasher.HashPassword(userId, password);

}
