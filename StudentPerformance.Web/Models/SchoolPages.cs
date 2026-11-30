namespace StudentPerformance.Web.Models;

public sealed record GradeInput(int StudentId, int PlanId, int? Value, DateOnly? Date, string? Comment, string? Kind);
public sealed record ResultsPage(string Title, List<string[]> Rows, string? FilterAction = null,
    DateOnly? From = null, DateOnly? To = null, List<string[]>? Groups = null, int GroupId = 0, bool Manage = false);
