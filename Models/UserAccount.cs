namespace BKMsystem.Models;

/// <summary>Учётная запись пользователя (таблица users).</summary>
public class UserAccount
{
    public int Id { get; set; }
    public string Login { get; set; } = "";
    public string FullName { get; set; } = "";
    public string Role { get; set; } = "";      // Pdo / Technologist / Accountant / Operator / Master / Director / Admin
    public bool IsApproved { get; set; }
    public string CreatedAt { get; set; } = "";
    /// <summary>
    /// Переопределение доступных вкладок через запятую (напр. "Dashboard,Plan,Logs").
    /// null = используются стандартные права роли.
    /// </summary>
    public string? AllowedTabs { get; set; }
}
