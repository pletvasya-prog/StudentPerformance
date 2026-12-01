using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using StudentPerformance.Web.Models;

namespace StudentPerformance.Web.Controllers;

[Authorize]
public sealed class SchoolController(SchoolStore store) : Controller
{
    private const string GradeRows = """
        SELECT u.Name, COALESCE(gr.Name,''), s.Name || ' · ' || s.Code, g.Value, g.Date, t.Name,
               COALESCE(g.Comment,''), g.Semester, g.Kind, g.Id
        FROM Grades g JOIN Users u ON u.Id=g.StudentId JOIN Users t ON t.Id=g.TeacherId
        JOIN Subjects s ON s.Id=g.SubjectId LEFT JOIN Groups gr ON gr.Id=u.GroupId
        """;
    private const string GradeOrder = " ORDER BY g.Date DESC, g.Id DESC";
    private const string PassedPlanItem = """
        EXISTS (SELECT 1 FROM Grades passed WHERE passed.StudentId=u.Id
            AND passed.SubjectId=p.SubjectId AND passed.Semester=p.Semester
            AND passed.Kind<>'current' AND passed.Value>=3)
        """;
    private int UserId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!, CultureInfo.InvariantCulture);
    private static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Today);

    public IActionResult Index() => View();

    [AllowAnonymous, HttpGet]
    public IActionResult Login() => User.Identity?.IsAuthenticated == true ? RedirectToAction(nameof(Index)) : View();

    [AllowAnonymous, HttpPost]
    public async Task<IActionResult> Login(string? login, string? password)
    {
        if (login is { Length: <= 64 } && password is { Length: <= 128 })
        {
            var key = login.Trim().ToLowerInvariant();
            var row = store.Query("SELECT Id, Name, Role, PasswordHash FROM Users WHERE Login=?1", key).SingleOrDefault();
            if (row is not null && new PasswordHasher<string>().VerifyHashedPassword(key, row[3], password) != PasswordVerificationResult.Failed)
            {
                Claim[] claims = [new(ClaimTypes.NameIdentifier, row[0]), new(ClaimTypes.Name, row[1]), new(ClaimTypes.Role, row[2])];
                var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
                await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal);
                return RedirectToAction(nameof(Index));
            }
        }
        ModelState.AddModelError("", "Проверьте логин и пароль.");
        return View();
    }

    [HttpPost]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToAction(nameof(Login));
    }

    public IActionResult Denied()
    {
        Response.StatusCode = 403;
        return View();
    }

    [Authorize(Roles = "Admin"), HttpGet]
    public IActionResult Directory(string kind = "subjects")
    {
        var table = DirectoryTable(kind);
        if (table is null) return NotFound();
        ViewBag.Kind = kind;
        return View(kind == "subjects"
            ? store.Query("SELECT Id,Name,Department,Code FROM Subjects ORDER BY Name,Code")
            : store.Query("SELECT Id,Name FROM Groups ORDER BY Name"));
    }

    [Authorize(Roles = "Admin"), HttpPost]
    public IActionResult Directory(string kind, int id, string? name, string operation, string? department, string? code)
    {
        var table = DirectoryTable(kind);
        if (table is null) return NotFound();
        var trimmed = name?.Trim();
        department = department?.Trim();
        code = code?.Trim().ToUpperInvariant();
        if (operation != "delete" && (trimmed is null || trimmed.Length is < 2 or > 100))
        {
            TempData["Error"] = "Введите название от 2 до 100 символов.";
            return RedirectToAction(nameof(Directory), new { kind });
        }
        if (kind == "subjects" && operation != "delete" &&
            (department is null || department.Length is < 2 or > 120 || code is null || code.Length is < 1 or > 32))
        {
            TempData["Error"] = "Укажите кафедру и уникальный код дисциплины.";
            return RedirectToAction(nameof(Directory), new { kind });
        }
        try
        {
            switch (operation)
            {
                case "add" when kind == "subjects":
                    store.Execute("INSERT INTO Subjects(Name,Department,Code) VALUES (?1,?2,?3)", trimmed, department, code); break;
                case "save" when kind == "subjects":
                    store.Execute("UPDATE Subjects SET Name=?1,Department=?2,Code=?3 WHERE Id=?4", trimmed, department, code, id); break;
                case "add": store.Execute("INSERT INTO Groups(Name) VALUES (?1)", trimmed); break;
                case "save": store.Execute("UPDATE Groups SET Name=?1 WHERE Id=?2", trimmed, id); break;
                case "delete": store.Query($"DELETE FROM {table} WHERE Id=?1", id); break;
                default: return BadRequest();
            }
            TempData["Notice"] = "Справочник обновлён.";
        }
        catch (SchoolDatabaseException error) when (error.Code == 19)
        {
            TempData["Error"] = operation == "delete"
                ? "Запись используется в системе. Удаление невозможно."
                : kind == "subjects" ? "Этот код дисциплины уже занят." : "Группа с таким названием уже существует.";
        }
        return RedirectToAction(nameof(Directory), new { kind });
    }

    private static string? DirectoryTable(string kind) => kind switch
    {
        "subjects" => "Subjects",
        "groups" => "Groups",
        _ => null
    };

    [Authorize(Roles = "Admin"), HttpGet]
    public IActionResult Students()
    {
        ViewBag.Groups = store.Query("SELECT Id,Name FROM Groups ORDER BY Name");
        return View(store.Query("""
            SELECT u.Id,u.Name,u.Login,COALESCE(u.GroupId,''),
                (SELECT COUNT(*) FROM GroupPlan p JOIN Groups gr ON gr.Id=p.GroupId
                 WHERE p.GroupId=u.GroupId AND p.Semester<gr.CurrentSemester AND NOT (
            """ + PassedPlanItem + """
                 )) FROM Users u
            WHERE u.Role='Student' ORDER BY u.Name
            """));
    }

    [Authorize(Roles = "Admin"), HttpPost]
    public IActionResult AddStudent(string? name, string? login, string? password, int groupId)
    {
        name = name?.Trim();
        login = login?.Trim().ToLowerInvariant();
        if (name is null || name.Length is < 2 or > 120 || login is null ||
            !System.Text.RegularExpressions.Regex.IsMatch(login, @"\A[a-z0-9._-]{3,64}\z") ||
            password is null || password.Length is < 8 or > 128 || string.IsNullOrWhiteSpace(password))
        {
            TempData["Error"] = "Укажите ФИО, логин из 3–64 латинских букв, цифр или знаков . _ - и пароль от 8 до 128 символов.";
            return RedirectToAction(nameof(Students));
        }

        try
        {
            var hash = new PasswordHasher<string>().HashPassword(login, password);
            var added = store.Execute("""
                INSERT INTO Users(Login,Name,Role,PasswordHash,GroupId)
                SELECT ?1,?2,'Student',?3,Id FROM Groups WHERE Id=?4
                """, login, name, hash, groupId);
            TempData[added == 1 ? "Notice" : "Error"] = added == 1 ? "Учащийся добавлен." : "Выберите существующую группу.";
        }
        catch (SchoolDatabaseException error) when (error.Code == 19)
        {
            TempData["Error"] = "Этот логин уже занят.";
        }
        return RedirectToAction(nameof(Students));
    }

    [Authorize(Roles = "Admin"), HttpPost]
    public IActionResult TransferStudent(int studentId, int groupId)
    {
        var changed = store.Execute("""
            UPDATE Users SET GroupId=?2 WHERE Id=?1 AND Role='Student'
                AND EXISTS (SELECT 1 FROM Groups WHERE Id=?2)
            """, studentId, groupId);
        TempData[changed == 1 ? "Notice" : "Error"] =
            changed == 1 ? "Группа учащегося обновлена." : "Проверьте учащегося и группу.";
        return RedirectToAction(nameof(Students));
    }

    [Authorize(Roles = "Admin"), HttpGet]
    public IActionResult Plan(int groupId)
    {
        var groups = store.Query("""
            SELECT gr.Id,gr.Name,gr.CurrentSemester,COALESCE(d.Code,''),COALESCE(d.Name,''),
                COALESCE(gr.DirectionCode,''),COALESCE(gr.DirectionName,''),COALESCE(gr.AdmissionYear,'')
            FROM Groups gr LEFT JOIN Departments d ON d.Code=gr.DepartmentCode ORDER BY d.Code,gr.Name
            """);
        var selected = groupId == 0 ? groups.FirstOrDefault() :
            groups.SingleOrDefault(row => row[0] == groupId.ToString(CultureInfo.InvariantCulture));
        if (groupId != 0 && selected is null) return NotFound();
        ViewBag.Groups = groups;
        ViewBag.Group = selected;
        ViewBag.Subjects = store.Query("SELECT Id,Name,Department,Code FROM Subjects ORDER BY Name,Code");
        var rows = selected is null ? [] : store.Query("""
            SELECT p.Id,p.Semester,s.Name,s.Department,s.Code,
                COALESCE((SELECT group_concat(u.Name, ', ') FROM PlanTeachers pt
                          JOIN Users u ON u.Id=pt.TeacherId WHERE pt.PlanId=p.Id),''), COALESCE(p.SourceIndex,'')
            FROM GroupPlan p JOIN Subjects s ON s.Id=p.SubjectId
            WHERE p.GroupId=?1 ORDER BY p.Semester,s.Name,s.Code
            """, int.Parse(selected[0], CultureInfo.InvariantCulture));
        return View(rows);
    }

    [Authorize(Roles = "Admin"), HttpPost]
    public IActionResult AddPlanItem(int groupId, int subjectId, int semester)
    {
        var added = semester is >= 1 and <= 12 && store.Execute("""
            INSERT OR IGNORE INTO GroupPlan(GroupId,SubjectId,Semester)
            SELECT gr.Id,s.Id,?3 FROM Groups gr CROSS JOIN Subjects s WHERE gr.Id=?1 AND s.Id=?2
            """, groupId, subjectId, semester) == 1;
        TempData[added ? "Notice" : "Error"] = added ? "Дисциплина добавлена в учебный план." :
            "Проверьте группу, дисциплину и номер семестра. Повторные записи не добавляются.";
        return RedirectToAction(nameof(Plan), new { groupId });
    }

    [Authorize(Roles = "Admin"), HttpPost]
    public IActionResult RemovePlanItem(int groupId, int planId)
    {
        var removed = store.Execute("""
            DELETE FROM GroupPlan WHERE Id=?1 AND GroupId=?2
                AND Semester>(SELECT CurrentSemester FROM Groups WHERE Id=?2)
            """, planId, groupId) == 1;
        TempData[removed ? "Notice" : "Error"] = removed ? "Дисциплина удалена из плана." :
            "Удалить из плана можно только дисциплину будущего семестра.";
        return RedirectToAction(nameof(Plan), new { groupId });
    }

    [Authorize(Roles = "Admin"), HttpPost]
    public IActionResult OpenNextSemester(int groupId, int nextSemester)
    {
        var opened = store.Execute("""
            UPDATE Groups SET CurrentSemester=?2 WHERE Id=?1 AND CurrentSemester+1=?2 AND ?2<=12
                AND EXISTS (SELECT 1 FROM GroupPlan WHERE GroupId=?1 AND Semester=?2)
            """, groupId, nextSemester) == 1;
        TempData[opened ? "Notice" : "Error"] = opened ? "Следующий семестр открыт." :
            "Обновите страницу и добавьте дисциплины в план следующего семестра.";
        return RedirectToAction(nameof(Plan), new { groupId });
    }

    [Authorize(Roles = "Admin"), HttpGet]
    public IActionResult Teaching(int planId)
    {
        var plan = store.Query("""
            SELECT p.GroupId,gr.Name,p.Semester,s.Name,s.Department,s.Code
            FROM GroupPlan p JOIN Groups gr ON gr.Id=p.GroupId JOIN Subjects s ON s.Id=p.SubjectId
            WHERE p.Id=?1
            """, planId).SingleOrDefault();
        if (plan is null) return NotFound();
        ViewBag.Plan = plan;
        ViewBag.PlanId = planId;
        return View(store.Query("""
            SELECT u.Id,u.Name,CASE WHEN pt.TeacherId IS NULL THEN '0' ELSE '1' END
            FROM Users u LEFT JOIN PlanTeachers pt ON pt.TeacherId=u.Id AND pt.PlanId=?1
            WHERE u.Role='Teacher' ORDER BY u.Name
            """, planId));
    }

    [Authorize(Roles = "Admin"), HttpPost]
    public IActionResult Teaching(int planId, int teacherId, string operation)
    {
        var changed = operation switch
        {
            "add" => store.Execute("""
                INSERT OR IGNORE INTO PlanTeachers(PlanId,TeacherId)
                SELECT p.Id,u.Id FROM GroupPlan p CROSS JOIN Users u
                WHERE p.Id=?1 AND u.Id=?2 AND u.Role='Teacher'
                """, planId, teacherId),
            "remove" => store.Execute("DELETE FROM PlanTeachers WHERE PlanId=?1 AND TeacherId=?2", planId, teacherId),
            _ => 0
        };
        TempData[changed == 1 ? "Notice" : "Error"] =
            changed == 1 ? "Назначение обновлено." : "Назначение не изменилось.";
        return RedirectToAction(nameof(Teaching), new { planId });
    }

    [Authorize(Roles = "Teacher"), HttpGet]
    public IActionResult Grade() => GradeForm(new(0, 0, null, Today, null, "current"));

    [Authorize(Roles = "Teacher"), HttpPost]
    public IActionResult Grade(GradeInput input)
    {
        var value = ValidateGrade(input);
        if (ModelState.IsValid)
        {
            var saved = store.Execute("""
                INSERT INTO Grades(StudentId,TeacherId,SubjectId,Value,Date,Comment,Semester,Kind)
                SELECT u.Id,?2,p.SubjectId,?4,?5,?6,p.Semester,?7
                FROM Users u JOIN Groups gr ON gr.Id=u.GroupId JOIN GroupPlan p ON p.GroupId=gr.Id
                JOIN PlanTeachers pt ON pt.PlanId=p.Id AND pt.TeacherId=?2
                WHERE u.Id=?1 AND u.Role='Student' AND p.Id=?3 AND p.Semester<=gr.CurrentSemester
                """, input.StudentId, UserId, input.PlanId, value, Iso(input.Date!.Value), input.Comment?.Trim(), input.Kind);
            if (saved == 1)
            {
                TempData["Notice"] = "Оценка сохранена.";
                return RedirectToAction(nameof(Grade));
            }
            ModelState.AddModelError("", "Выберите открытый предмет группы учащегося, назначенный вам.");
        }
        return GradeForm(input);
    }

    private int? ValidateGrade(GradeInput input)
    {
        if (input.Kind is not ("current" or "credit" or "graded-credit" or "exam"))
            ModelState.AddModelError("", "Выберите тип оценки.");
        if (input.Kind == "credit" && input.Value is not (0 or 1))
            ModelState.AddModelError("", "Для зачёта выберите «Зачтено» или «Не зачтено».");
        if (input.Kind != "credit" && input.Value is (null or < 2 or > 5))
            ModelState.AddModelError("", "Выберите оценку от 2 до 5.");
        if (input.Date is null || input.Date > Today)
            ModelState.AddModelError("", "Укажите дату выставления. Она не может быть позднее сегодняшней.");
        if (input.Comment?.Length > 300)
            ModelState.AddModelError("", "Комментарий должен содержать до 300 символов.");
        return input.Kind == "credit" ? (input.Value == 1 ? 5 : 2) : input.Value;
    }

    [Authorize(Roles = "Teacher"), HttpGet]
    public IActionResult ManageGrades() => View("Results", new ResultsPage("Выставленные оценки",
        store.Query(GradeRows + " WHERE g.TeacherId=?1" + GradeOrder, UserId),
        Manage: true));

    [Authorize(Roles = "Teacher"), HttpGet]
    public IActionResult EditGrade(int id)
    {
        var row = FindOwnedGrade(id);
        if (row is null) return NotFound();
        var value = row[8] == "credit" ? (row[3] == "5" ? 1 : 0) : int.Parse(row[3], CultureInfo.InvariantCulture);
        return EditGradeForm(id, row, new GradeInput(0, 0, value,
            DateOnly.ParseExact(row[4], "yyyy-MM-dd", CultureInfo.InvariantCulture), row[6], row[8]));
    }

    [Authorize(Roles = "Teacher"), HttpPost]
    public IActionResult EditGrade(int id, GradeInput input)
    {
        var row = FindOwnedGrade(id);
        if (row is null) return NotFound();
        var value = ValidateGrade(input);
        if (!ModelState.IsValid) return EditGradeForm(id, row, input);
        if (store.Execute("""
            UPDATE Grades SET Value=?3,Date=?4,Comment=?5,Kind=?6 WHERE Id=?1 AND TeacherId=?2
            """, id, UserId, value, Iso(input.Date!.Value), input.Comment?.Trim(), input.Kind) == 0)
            return NotFound();
        TempData["Notice"] = "Оценка обновлена.";
        return RedirectToAction(nameof(ManageGrades));
    }

    [Authorize(Roles = "Teacher"), HttpPost]
    public IActionResult DeleteGrade(int id)
    {
        if (store.Execute("DELETE FROM Grades WHERE Id=?1 AND TeacherId=?2", id, UserId) == 0)
            return NotFound();
        TempData["Notice"] = "Оценка удалена.";
        return RedirectToAction(nameof(ManageGrades));
    }

    private string[]? FindOwnedGrade(int id) =>
        store.Query(GradeRows + " WHERE g.Id=?1 AND g.TeacherId=?2", id, UserId).SingleOrDefault();

    private IActionResult EditGradeForm(int id, string[] row, GradeInput input)
    {
        ViewBag.GradeId = id;
        ViewBag.GradeContext = $"{row[0]} · {row[2]} · {row[7]}-й семестр";
        return View("EditGrade", input);
    }

    private IActionResult GradeForm(GradeInput input)
    {
        ViewBag.Students = store.Query("""
            SELECT u.Id,u.Name || ' · ' || gr.Name,gr.Id
            FROM Users u JOIN Groups gr ON gr.Id=u.GroupId
            WHERE u.Role='Student' AND EXISTS (
                SELECT 1 FROM GroupPlan p JOIN PlanTeachers pt ON pt.PlanId=p.Id
                WHERE p.GroupId=gr.Id AND p.Semester<=gr.CurrentSemester AND pt.TeacherId=?1)
            ORDER BY gr.Name,u.Name
            """, UserId);
        ViewBag.Subjects = store.Query("""
            SELECT p.Id,gr.Name || ' · ' || p.Semester || '-й семестр · ' || s.Name ||
                   ' (' || s.Code || ', ' || s.Department || ')', gr.Id
            FROM GroupPlan p JOIN PlanTeachers pt ON pt.PlanId=p.Id
            JOIN Subjects s ON s.Id=p.SubjectId JOIN Groups gr ON gr.Id=p.GroupId
            WHERE pt.TeacherId=?1 AND p.Semester<=gr.CurrentSemester
            ORDER BY gr.Name,p.Semester,s.Name,s.Code
            """, UserId);
        return View("Grade", input);
    }

    [Authorize(Roles = "Student")]
    public IActionResult Mine() => View("Results", new ResultsPage("Мои оценки",
        store.Query(GradeRows + " WHERE g.StudentId=?1" + GradeOrder, UserId)));

    [Authorize(Roles = "Student")]
    public IActionResult Curriculum()
    {
        ViewBag.Group = store.Query("""
            SELECT gr.Name,gr.CurrentSemester FROM Users u JOIN Groups gr ON gr.Id=u.GroupId WHERE u.Id=?1
            """, UserId).SingleOrDefault();
        return View(store.Query("""
            SELECT p.Semester,s.Name,s.Department,s.Code,
                CASE WHEN p.Semester=gr.CurrentSemester THEN 'current'
                     WHEN
            """ + " " + PassedPlanItem + " " + """
                     THEN 'passed' ELSE 'debt' END
            FROM Users u JOIN Groups gr ON gr.Id=u.GroupId JOIN GroupPlan p ON p.GroupId=gr.Id
            JOIN Subjects s ON s.Id=p.SubjectId
            WHERE u.Id=?1 AND p.Semester<=gr.CurrentSemester
            ORDER BY p.Semester DESC,s.Name,s.Code
            """, UserId));
    }
    [Authorize(Roles = "Teacher")]
    public IActionResult Sheet(int groupId, DateOnly? from, DateOnly? to)
    {
        var groups = store.Query("SELECT Id,Name FROM Groups ORDER BY Name");
        var firstDate = from ?? Today.AddDays(-30);
        var lastDate = to ?? Today;
        List<string[]> rows = [];
        if (groupId <= 0 || !groups.Any(row => row[0] == groupId.ToString(CultureInfo.InvariantCulture)))
        {
            if (Request.Query.Count > 0) ModelState.AddModelError("", "Выберите учебную группу.");
        }
        else if (ValidPeriod(firstDate, lastDate))
        {
            rows = store.Query("""
                SELECT u.Name, gr.Name, COALESCE(s.Name || ' · ' || s.Code,''), COALESCE(g.Value,''), COALESCE(g.Date,''),
                       COALESCE(t.Name,''), COALESCE(g.Comment,''),COALESCE(g.Semester,''),COALESCE(g.Kind,'')
                FROM Users u JOIN Groups gr ON gr.Id=u.GroupId
                LEFT JOIN Grades g ON g.StudentId=u.Id AND g.Date BETWEEN ?2 AND ?3
                LEFT JOIN Users t ON t.Id=g.TeacherId LEFT JOIN Subjects s ON s.Id=g.SubjectId
                WHERE u.Role='Student' AND gr.Id=?1 ORDER BY u.Name,g.Date DESC,g.Id DESC
                """, groupId, Iso(firstDate), Iso(lastDate));
        }
        return View("Results", new ResultsPage("Ведомость по группе", rows, "Sheet", firstDate, lastDate, groups, groupId));
    }

    [Authorize(Roles = "Admin")]
    public IActionResult Report(DateOnly? from, DateOnly? to)
    {
        var firstDate = from ?? Today.AddDays(-30);
        var lastDate = to ?? Today;
        List<string[]> rows = ValidPeriod(firstDate, lastDate)
            ? store.Query(GradeRows + " WHERE g.Date BETWEEN ?1 AND ?2" + GradeOrder, Iso(firstDate), Iso(lastDate))
            : [];
        return View("Results", new ResultsPage("Отчёт за период", rows, "Report", firstDate, lastDate));
    }

    private bool ValidPeriod(DateOnly from, DateOnly to)
    {
        if (from > to) ModelState.AddModelError("", "Дата начала должна быть не позднее даты окончания.");
        return ModelState.IsValid;
    }
}
