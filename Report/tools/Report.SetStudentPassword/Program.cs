using System.Data.OleDb;
using Microsoft.AspNetCore.Identity;
using Report.Web.Authentication;

if (args.Length is < 2 or > 3 || (args.Length == 3 && args[2] != "--verify"))
{
    Console.Error.WriteLine("Usage: Report.SetStudentPassword <Student.accdb path> <student id> [--verify]");
    return 2;
}

var databasePath = Path.GetFullPath(args[0]);
var studentId = args[1].Trim();
var verifyOnly = args.Length == 3;
var password = ReadPassword(verifyOnly ? "Student password to verify: " : "New student password: ");
var confirmation = verifyOnly ? string.Empty : ReadPassword("Confirm student password: ");

try
{
    var hasher = new PasswordHasher<string>();
    var connectionString = new OleDbConnectionStringBuilder
    {
        Provider = "Microsoft.ACE.OLEDB.12.0",
        DataSource = databasePath,
        PersistSecurityInfo = false
    }.ConnectionString;

    using var connection = new OleDbConnection(connectionString);
    connection.Open();

    if (verifyOnly)
    {
        using var verifyCommand = new OleDbCommand(
            "SELECT DB_Password FROM Student WHERE DB_Id = ?", connection);
        verifyCommand.Parameters.Add(new OleDbParameter { OleDbType = OleDbType.VarWChar, Value = studentId });
        var storedHash = verifyCommand.ExecuteScalar() as string;
        var verification = new StudentPasswordHashVerifier(hasher).Verify(studentId, storedHash ?? string.Empty, password);
        if (!verification.Succeeded)
        {
            Console.Error.WriteLine("Student password verification failed.");
            return 5;
        }

        Console.WriteLine($"Student password verified for {studentId}.");
        return 0;
    }

    if (!string.Equals(password, confirmation, StringComparison.Ordinal))
    {
        Console.Error.WriteLine("Passwords do not match. No changes were made.");
        return 3;
    }

    var passwordHash = hasher.HashPassword(studentId, password);
    using var transaction = connection.BeginTransaction();
    using var command = new OleDbCommand(
        "UPDATE Student SET DB_Password = ? WHERE DB_Id = ?", connection, transaction);
    command.Parameters.Add(new OleDbParameter { OleDbType = OleDbType.VarWChar, Value = passwordHash });
    command.Parameters.Add(new OleDbParameter { OleDbType = OleDbType.VarWChar, Value = studentId });
    if (command.ExecuteNonQuery() != 1)
    {
        transaction.Rollback();
        Console.Error.WriteLine("Exactly one matching student is required. No changes were made.");
        return 4;
    }
    transaction.Commit();
    Console.WriteLine($"Student password updated for {studentId} using ASP.NET Core PasswordHasher.");
    return 0;
}
finally
{
    password = string.Empty;
    confirmation = string.Empty;
}

static string ReadPassword(string prompt)
{
    Console.Write(prompt);
    var value = new List<char>();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter)
        {
            Console.WriteLine();
            return new string([.. value]);
        }
        if (key.Key == ConsoleKey.Backspace)
        {
            if (value.Count > 0) value.RemoveAt(value.Count - 1);
            continue;
        }
        if (!char.IsControl(key.KeyChar)) value.Add(key.KeyChar);
    }
}
