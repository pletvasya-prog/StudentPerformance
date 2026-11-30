using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Identity;

namespace StudentPerformance.Web.Models;

public sealed class SchoolStore(IWebHostEnvironment environment, IConfiguration configuration)
{
    private readonly string path = configuration["SchoolDatabase"] ??
        Path.Combine(environment.ContentRootPath, "App_Data", "school.db");

    public void Initialize()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var db = new SchoolDatabase(path);
        db.Run("""
            CREATE TABLE IF NOT EXISTS Groups(Id INTEGER PRIMARY KEY, Name TEXT NOT NULL UNIQUE);
            CREATE TABLE IF NOT EXISTS Subjects(Id INTEGER PRIMARY KEY, Name TEXT NOT NULL UNIQUE);
            CREATE TABLE IF NOT EXISTS Users(
                Id INTEGER PRIMARY KEY, Login TEXT NOT NULL UNIQUE, Name TEXT NOT NULL,
                Role TEXT NOT NULL CHECK(Role IN ('Admin','Teacher','Student')),
                PasswordHash TEXT NOT NULL, GroupId INTEGER REFERENCES Groups(Id));
            CREATE TABLE IF NOT EXISTS Grades(
                Id INTEGER PRIMARY KEY, StudentId INTEGER NOT NULL REFERENCES Users(Id),
                TeacherId INTEGER NOT NULL REFERENCES Users(Id), SubjectId INTEGER NOT NULL REFERENCES Subjects(Id),
                Value INTEGER NOT NULL CHECK(Value BETWEEN 2 AND 5),
                Date TEXT NOT NULL, Comment TEXT);
            """);
        db.Run("PRAGMA foreign_keys=OFF; BEGIN IMMEDIATE");
        try
        {
            var fresh = db.Query("SELECT Id FROM Users LIMIT 1").Count == 0;
            if (fresh)
            {
                db.Run("INSERT OR IGNORE INTO Groups VALUES (1,'ПРИ-124'), (2,'ПРИ-125')");
                db.Run("INSERT OR IGNORE INTO Subjects VALUES (1,'Технологии программирования'), (2,'Базы данных')");
                SeedUser(db, 1, "admin", "Администратор", "Admin", "AdminDemo!2026", null);
                SeedUser(db, 2, "teacher", "Смирнова Анна Игоревна", "Teacher", "TeacherDemo!2026", null);
                SeedUser(db, 3, "student", "Иванов Максим Андреевич", "Student", "StudentDemo!2026", 1);
                SeedUser(db, 4, "student2", "Петрова Дарья Олеговна", "Student", "Student2Demo!2026", 1);
            }
            if (db.Query("PRAGMA user_version")[0][0] == "0")
            {
                db.Run("""
                    CREATE TABLE IF NOT EXISTS TeacherSubjects(
                        TeacherId INTEGER NOT NULL REFERENCES Users(Id),
                        SubjectId INTEGER NOT NULL REFERENCES Subjects(Id) ON DELETE CASCADE,
                        PRIMARY KEY(TeacherId, SubjectId));
                    INSERT OR IGNORE INTO TeacherSubjects(TeacherId, SubjectId)
                    SELECT u.Id, s.Id FROM Users u CROSS JOIN Subjects s
                    WHERE u.Login='teacher' AND u.Role='Teacher' AND s.Name='Технологии программирования';
                    PRAGMA user_version=1;
                    """);
            }
            if (db.Query("PRAGMA user_version")[0][0] == "1")
            {
                db.Run("""
                    CREATE TABLE SubjectCatalog(
                        Id INTEGER PRIMARY KEY, Name TEXT NOT NULL, Department TEXT NOT NULL,
                        Code TEXT NOT NULL COLLATE NOCASE UNIQUE);
                    INSERT INTO SubjectCatalog SELECT Id,Name,'Кафедра не указана','OLD-'||Id FROM Subjects;
                    DROP TABLE Subjects;
                    ALTER TABLE SubjectCatalog RENAME TO Subjects;
                    ALTER TABLE Groups ADD COLUMN CurrentSemester INTEGER NOT NULL DEFAULT 1
                        CHECK(CurrentSemester BETWEEN 1 AND 12);
                    ALTER TABLE Grades ADD COLUMN Semester INTEGER NOT NULL DEFAULT 1
                        CHECK(Semester BETWEEN 1 AND 12);
                    CREATE TABLE GroupPlan(
                        Id INTEGER PRIMARY KEY, GroupId INTEGER NOT NULL REFERENCES Groups(Id),
                        SubjectId INTEGER NOT NULL REFERENCES Subjects(Id),
                        Semester INTEGER NOT NULL CHECK(Semester BETWEEN 1 AND 12),
                        UNIQUE(GroupId, SubjectId, Semester));
                    CREATE TABLE PlanTeachers(
                        PlanId INTEGER NOT NULL REFERENCES GroupPlan(Id) ON DELETE CASCADE,
                        TeacherId INTEGER NOT NULL REFERENCES Users(Id), PRIMARY KEY(PlanId, TeacherId));
                    CREATE INDEX GradesByStudentSubjectSemester ON Grades(StudentId,SubjectId,Semester);
                    INSERT INTO GroupPlan(GroupId,SubjectId,Semester)
                        SELECT g.Id,s.Id,1 FROM Groups g CROSS JOIN Subjects s;
                    INSERT INTO PlanTeachers SELECT p.Id,ts.TeacherId
                        FROM GroupPlan p JOIN TeacherSubjects ts ON ts.SubjectId=p.SubjectId;
                    DROP TABLE TeacherSubjects;
                    PRAGMA user_version=2;
                    """);
                var nextId = int.Parse(db.Query("SELECT COALESCE(MAX(Id),0)+1 FROM Users")[0][0]);
                SeedUser(db, nextId, "teacher2", "Кузнецов Илья Сергеевич", "Teacher", "Teacher2Demo!2026", null);
            }
            var schemaVersion = db.Query("PRAGMA user_version")[0][0];
            if (schemaVersion is "2" or "3")
            {
                if (fresh)
                    db.Run("DELETE FROM PlanTeachers; DELETE FROM GroupPlan; DELETE FROM Subjects; DELETE FROM Groups WHERE Id=2;");
                VlsuPlanSeed.Import(db, fresh, schemaVersion == "2");
                schemaVersion = "4";
            }
            if (schemaVersion == "4")
            {
                VlsuPlanSeed.SeedSeniorGrades(db);
                schemaVersion = "5";
            }
            if (schemaVersion == "5")
            {
                db.Run("""
                    ALTER TABLE Grades ADD COLUMN Kind TEXT NOT NULL DEFAULT 'current'
                        CHECK(Kind IN ('current','credit','graded-credit','exam'));
                    UPDATE Grades SET Kind='graded-credit' WHERE Comment='Демонстрационный результат за семестр';
                    PRAGMA user_version=6;
                    """);
            }
            if (db.Query("PRAGMA foreign_key_check").Count > 0)
                throw new InvalidOperationException("Не удалось обновить связи учебного плана.");
            db.Run("COMMIT");
        }
        catch
        {
            db.Run("ROLLBACK");
            throw;
        }
        finally
        {
            db.Run("PRAGMA foreign_keys=ON");
        }
    }

    internal static void SeedUser(SchoolDatabase db, int id, string login, string name, string role, string password, int? group)
    {
        var hash = new PasswordHasher<string>().HashPassword(login, password);
        db.Query("INSERT OR IGNORE INTO Users VALUES (?1,?2,?3,?4,?5,?6)", id, login, name, role, hash, group);
    }

    public List<string[]> Query(string sql, params object?[] parameters)
    {
        using var db = new SchoolDatabase(path);
        return db.Query(sql, parameters);
    }

    public int Execute(string sql, params object?[] parameters)
    {
        using var db = new SchoolDatabase(path);
        db.Query(sql, parameters);
        return db.Changes;
    }
}

internal sealed class SchoolDatabase : IDisposable
{
    private IntPtr db;
    public int Changes => CountChanges(db);
    public SchoolDatabase(string path)
    {
        var code = Open(path, out db);
        if (code != 0)
        {
            Dispose();
            throw new InvalidOperationException($"Не удалось открыть SQLite ({code}).");
        }

        try
        {
            Check(BusyTimeout(db, 5000));
            Run("PRAGMA foreign_keys=ON");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Run(string sql) => Check(Exec(db, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));

    public List<string[]> Query(string sql, params object?[] parameters)
    {
        Check(Prepare(db, sql, -1, out var statement, IntPtr.Zero));
        try
        {
            for (var i = 0; i < parameters.Length; i++)
            {
                var index = i + 1;
                Check(parameters[i] switch
                {
                    null => BindNull(statement, index),
                    int number => BindInt(statement, index, number),
                    string value => BindText(statement, index, value, -1, new IntPtr(-1)),
                    _ => throw new ArgumentException("Неподдерживаемый тип параметра.")
                });
            }

            var rows = new List<string[]>();
            int result;
            while ((result = Step(statement)) == 100)
            {
                var row = new string[ColumnCount(statement)];
                for (var i = 0; i < row.Length; i++)
                    row[i] = Marshal.PtrToStringUTF8(ColumnText(statement, i)) ?? "";
                rows.Add(row);
            }
            if (result != 101) Check(result);
            return rows;
        }
        finally
        {
            FinalizeStatement(statement);
        }
    }

    private void Check(int code)
    {
        if (code != 0)
            throw new SchoolDatabaseException(code, Marshal.PtrToStringUTF8(ErrorMessage(db)) ?? "Ошибка SQLite.");
    }

    public void Dispose()
    {
        if (db == IntPtr.Zero) return;
        Close(db);
        db = IntPtr.Zero;
    }

    private const string Sqlite = "winsqlite3.dll";
    [DllImport(Sqlite, EntryPoint = "sqlite3_changes", CallingConvention = CallingConvention.Cdecl)]
    private static extern int CountChanges(IntPtr database);
    [DllImport(Sqlite, EntryPoint = "sqlite3_open", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr database);
    [DllImport(Sqlite, EntryPoint = "sqlite3_close", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Close(IntPtr database);
    [DllImport(Sqlite, EntryPoint = "sqlite3_busy_timeout", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BusyTimeout(IntPtr database, int milliseconds);
    [DllImport(Sqlite, EntryPoint = "sqlite3_exec", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Exec(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr arg, IntPtr error);
    [DllImport(Sqlite, EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Prepare(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int length, out IntPtr statement, IntPtr tail);
    [DllImport(Sqlite, EntryPoint = "sqlite3_bind_null", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BindNull(IntPtr statement, int index);
    [DllImport(Sqlite, EntryPoint = "sqlite3_bind_int", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BindInt(IntPtr statement, int index, int value);
    [DllImport(Sqlite, EntryPoint = "sqlite3_bind_text", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BindText(IntPtr statement, int index, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int length, IntPtr destructor);
    [DllImport(Sqlite, EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Step(IntPtr statement);
    [DllImport(Sqlite, EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FinalizeStatement(IntPtr statement);
    [DllImport(Sqlite, EntryPoint = "sqlite3_column_count", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ColumnCount(IntPtr statement);
    [DllImport(Sqlite, EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ColumnText(IntPtr statement, int index);
    [DllImport(Sqlite, EntryPoint = "sqlite3_errmsg", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ErrorMessage(IntPtr database);
}

public sealed class SchoolDatabaseException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}
