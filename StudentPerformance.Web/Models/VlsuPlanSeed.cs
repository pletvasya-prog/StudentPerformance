using System.Globalization;
using System.Text.Json;

namespace StudentPerformance.Web.Models;

internal static class VlsuPlanSeed
{
    private const string Ispi = "Информационные системы и программная инженерия";
    private const string Vtsu = "Вычислительная техника и системы управления";

    public static void Import(SchoolDatabase db, bool fresh, bool createDepartments)
    {
        using var resource = typeof(VlsuPlanSeed).Assembly.GetManifestResourceStream(
            "StudentPerformance.Web.Models.VlsuPlans.json")
            ?? throw new InvalidOperationException("В сборке отсутствуют учебные планы ВлГУ.");
        var programs = JsonSerializer.Deserialize<ProgramPlan[]>(resource)
            ?? throw new InvalidOperationException("Не удалось прочитать учебные планы ВлГУ.");
        if (createDepartments)
        {
            db.Run("""
                CREATE TABLE Departments(Code TEXT PRIMARY KEY, Name TEXT NOT NULL);
                ALTER TABLE Groups ADD COLUMN DepartmentCode TEXT REFERENCES Departments(Code);
                ALTER TABLE Groups ADD COLUMN DirectionCode TEXT;
                ALTER TABLE Groups ADD COLUMN DirectionName TEXT;
                ALTER TABLE GroupPlan ADD COLUMN SourceIndex TEXT;
                """);
            db.Query("INSERT INTO Departments VALUES (?1,?2),(?3,?4)", "ИСПИ", Ispi, "ВТСУ", Vtsu);
        }
        db.Run("ALTER TABLE Groups ADD COLUMN AdmissionYear INTEGER");
        foreach (var program in programs)
        {
            var initialSemester = program.Year == 2025 ? 3 : 5;
            db.Query("""
                INSERT OR IGNORE INTO Groups(Name,CurrentSemester) VALUES (?1,?2)
                """, program.Group, initialSemester);
            db.Query("""
                UPDATE Groups SET DepartmentCode=?2,DirectionCode=?3,DirectionName=?4,
                    CurrentSemester=CASE WHEN ?5=1 THEN ?6 ELSE CurrentSemester END, AdmissionYear=?7 WHERE Name=?1
                """, program.Group, program.Department, program.Direction, program.Name, fresh ? 1 : 0, initialSemester, program.Year);
            foreach (var item in program.Classes)
            {
                var department = item.DepartmentCode switch
                {
                    24 => Vtsu,
                    25 => Ispi,
                    _ => $"Кафедра № {item.DepartmentCode}"
                };
                db.Query("""
                    INSERT OR IGNORE INTO Subjects(Name,Department,Code) VALUES (?1,?2,?3)
                    """, item.Name, department, item.Code);
                db.Query("""
                    INSERT OR IGNORE INTO GroupPlan(GroupId,SubjectId,Semester,SourceIndex)
                    SELECT gr.Id,s.Id,?3,?4 FROM Groups gr CROSS JOIN Subjects s
                    WHERE gr.Name=?1 AND s.Code=?2
                    """, program.Group, item.Code, item.Semester, item.Index);
            }
            var teacher = program.Department == "ИСПИ" ? "teacher" : "teacher2";
            db.Query("""
                INSERT OR IGNORE INTO PlanTeachers
                SELECT p.Id,u.Id FROM GroupPlan p JOIN Groups gr ON gr.Id=p.GroupId CROSS JOIN Users u
                WHERE gr.Name=?1 AND u.Login=?2 AND u.Role='Teacher' AND p.SourceIndex IS NOT NULL
                """, program.Group, teacher);
        }
        SeedRosters(db, programs);
        db.Run("""
            INSERT OR IGNORE INTO PlanTeachers
            SELECT p.Id,u.Id FROM GroupPlan p JOIN Groups gr ON gr.Id=p.GroupId CROSS JOIN Users u
            WHERE gr.Name='ПРИ-124' AND p.Semester=5 AND u.Login='teacher2' AND u.Role='Teacher'
                AND p.Id=(SELECT MIN(p2.Id) FROM GroupPlan p2 WHERE p2.GroupId=gr.Id AND p2.Semester=5);
            PRAGMA user_version=4;
            """);
    }

    private static void SeedRosters(SchoolDatabase db, ProgramPlan[] programs)
    {
        string[] surnames = ["Андреев", "Беляева", "Волков", "Громова", "Данилов",
            "Егорова", "Жуков", "Зайцева", "Киселёв", "Лебедева"];
        string[][] names =
        [
            ["Алексей", "Анна", "Борис", "Вера", "Денис", "Елена", "Игорь", "Кира", "Лев", "Мария"],
            ["Матвей", "Нина", "Олег", "Полина", "Роман", "Софья", "Тимур", "Ульяна", "Фёдор", "Юлия"],
            ["Аркадий", "Арина", "Вадим", "Валерия", "Глеб", "Дарья", "Егор", "Екатерина", "Илья", "Ксения"],
            ["Кирилл", "Лилия", "Михаил", "Маргарита", "Никита", "Наталья", "Павел", "Ольга", "Руслан", "Татьяна"]
        ];
        string[] patronymics = ["Александрович", "Александровна", "Андреевич", "Андреевна"];
        var id = int.Parse(db.Query("SELECT COALESCE(MAX(Id),0) FROM Users")[0][0]);
        foreach (var program in programs)
        {
            var groupId = int.Parse(db.Query("SELECT Id FROM Groups WHERE Name=?1", program.Group)[0][0]);
            var rosterSize = int.Parse(db.Query("SELECT COUNT(*) FROM Users WHERE GroupId=?1 AND Role='Student'", groupId)[0][0]);
            var direction = int.Parse(program.Direction[^2..]);
            var loginPrefix = $"demo-{direction:00}-{program.Year % 100}";
            for (var suffix = 1; rosterSize < 10; suffix++)
            {
                var login = $"{loginPrefix}-{suffix:00}";
                if (db.Query("SELECT Id FROM Users WHERE Login=?1", login).Count > 0) continue;
                var index = (suffix - 1) % surnames.Length;
                var patronymic = patronymics[(program.Year == 2025 ? 2 : 0) + index % 2];
                var name = $"{surnames[index]} {names[direction - 1][index]} {patronymic}";
                SchoolStore.SeedUser(db, ++id, login, name, "Student", "StudentDemo!2026", groupId);
                rosterSize++;
            }
        }
    }

    public static void SeedSeniorGrades(SchoolDatabase db)
    {
        var groups = db.Query("SELECT Id,Name,DirectionCode FROM Groups WHERE AdmissionYear=2024");
        foreach (var group in groups)
        {
            var groupId = int.Parse(group[0], CultureInfo.InvariantCulture);
            var students = db.Query("""
                SELECT Id FROM Users WHERE GroupId=?1 AND Role='Student'
                    AND (Login GLOB ?2 OR (?3='ПРИ-124' AND Login IN ('student','student2')))
                ORDER BY Id
                """, groupId, $"demo-{group[2][^2..]}-24-[0-9][0-9]", group[1]);
            for (var index = 0; index < students.Count; index++)
            {
                var studentId = int.Parse(students[index][0], CultureInfo.InvariantCulture);
                var openDebts = students.Count < 2 ? 0
                    : index == students.Count - 1 ? 4 : index == students.Count - 2 ? 2 : 0;
                var missing = db.Query("""
                    SELECT p.SubjectId,p.Semester,MIN(pt.TeacherId)
                    FROM GroupPlan p JOIN Groups gr ON gr.Id=p.GroupId
                    JOIN PlanTeachers pt ON pt.PlanId=p.Id
                    WHERE p.GroupId=?1 AND p.SourceIndex IS NOT NULL
                        AND p.Semester<gr.CurrentSemester AND p.Semester<=4
                        AND NOT EXISTS (SELECT 1 FROM Grades g WHERE g.StudentId=?2
                            AND g.SubjectId=p.SubjectId AND g.Semester=p.Semester AND g.Value>=3)
                    GROUP BY p.Id ORDER BY p.Semester DESC,p.SubjectId
                    """, groupId, studentId);
                foreach (var item in missing.Skip(openDebts))
                {
                    var subjectId = int.Parse(item[0], CultureInfo.InvariantCulture);
                    var semester = int.Parse(item[1], CultureInfo.InvariantCulture);
                    var teacherId = int.Parse(item[2], CultureInfo.InvariantCulture);
                    var date = new DateOnly(2024 + (semester + 1) / 2, semester % 2 == 0 ? 6 : 1, 25);
                    var value = 3 + (studentId + subjectId + semester) % 3;
                    db.Query("""
                        INSERT INTO Grades(StudentId,TeacherId,SubjectId,Value,Date,Comment,Semester)
                        VALUES (?1,?2,?3,?4,?5,'Демонстрационный результат за семестр',?6)
                        """, studentId, teacherId, subjectId, value, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), semester);
                }
            }
        }
        db.Run("PRAGMA user_version=5");
    }

    private sealed record ProgramPlan(string Group, string Direction, string Name, string Department, int Year, PlanClass[] Classes);
    private sealed record PlanClass(int Semester, string Index, string Code, string Name, int DepartmentCode);
}
