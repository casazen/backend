using System.ComponentModel.DataAnnotations;

namespace Casazen.Web.DTOs.Users;

public class ChangeRoleDto
{
    [Required]
    public string Role { get; set; } = string.Empty;
}

public class UpdateUserRolesDto
{
    [Required]
    public List<string> Roles { get; set; } = [];
}

public class UserRolesDto
{
    public string Id { get; set; } = string.Empty;
    public List<string> Roles { get; set; } = [];

    public List<string> RolesGranted { get; set; } = [];

    public List<string> RolesRevoked { get; set; } = [];
}
