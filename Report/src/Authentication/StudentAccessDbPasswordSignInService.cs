using System.Data;
using System.Data.OleDb;
using Microsoft.Extensions.Options;
using Report.Web.Options;

namespace Report.Web.Authentication;

public sealed class StudentAccessDbPasswordSignInService(
    IWebHostEnvironment environment,
    IOptionsMonitor<ReportOptions> options,
    IStudentPasswordHashVerifier passwordVerifier,
    ILogger<StudentAccessDbPasswordSignInService> logger) : IStudentPasswordSignInService
{
    public ValueTask<StudentSignInDecision> AuthenticateAsync(
        PasswordLoginRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.UserId) || string.IsNullOrWhiteSpace(request.Passphrase)
            || string.IsNullOrEmpty(request.Password))
            return ValueTask.FromResult(StudentSignInDecision.Failed);

        try
        {
            var studentOptions = options.CurrentValue.StudentAuth;
            var classNameColumn = studentOptions.GetClassNameColumn();
            using var connection = Open(environment, studentOptions);
            using var command = new OleDbCommand(
                $"SELECT TOP 2 [DB_Id], [DB_Name], [DB_Password] FROM [Student] WHERE [DB_Id] = ? AND [{classNameColumn}] = ?",
                connection);
            command.Parameters.Add(new OleDbParameter { OleDbType = OleDbType.VarWChar, Value = request.UserId.Trim() });
            command.Parameters.Add(new OleDbParameter { OleDbType = OleDbType.VarWChar, Value = request.Passphrase.Trim() });
            using var reader = command.ExecuteReader();
            if (reader is null || !reader.Read())
                return ValueTask.FromResult(StudentSignInDecision.Failed);

            var userId = reader.GetString(0);
            var displayName = reader.GetString(1);
            var storedHash = reader.GetString(2);
            if (reader.Read() || !passwordVerifier.Verify(userId, storedHash, request.Password).Succeeded)
                return ValueTask.FromResult(StudentSignInDecision.Failed);

            return ValueTask.FromResult(new StudentSignInDecision(true, displayName));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Student database authentication failed.");
            return ValueTask.FromResult(StudentSignInDecision.Failed);
        }
    }

    public static void ValidateDatabase(IWebHostEnvironment environment, StudentAuthOptions options)
    {
        var classNameColumn = options.GetClassNameColumn();
        using var connection = Open(environment, options);
        using var command = new OleDbCommand(
            $"SELECT TOP 1 [{classNameColumn}], [DB_Id], [DB_Name], [DB_Password] FROM [Student]", connection);
        using var reader = command.ExecuteReader(CommandBehavior.SchemaOnly);
        _ = reader?.GetSchemaTable() ?? throw new InvalidDataException("學生資料庫結構不完整。");
        if (reader.GetFieldType(0) != typeof(string))
            throw new InvalidDataException("學生班級代碼欄位必須為文字型別。");
    }

    private static OleDbConnection Open(IWebHostEnvironment environment, StudentAuthOptions options)
    {
        var path = string.IsNullOrWhiteSpace(options.DatabasePath)
            ? Path.Combine(environment.ContentRootPath, "App_Data", "Student.accdb")
            : Path.GetFullPath(options.DatabasePath, environment.ContentRootPath);
        if (!File.Exists(path)) throw new FileNotFoundException("找不到學生資料庫。", path);

        var connectionString = new OleDbConnectionStringBuilder
        {
            Provider = "Microsoft.ACE.OLEDB.12.0",
            DataSource = path,
            PersistSecurityInfo = false
        };
        connectionString["Mode"] = "Read";
        var connection = new OleDbConnection(connectionString.ConnectionString);
        connection.Open();
        return connection;
    }
}
