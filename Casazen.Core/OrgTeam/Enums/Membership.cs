namespace Casazen.Core.Entities.Enums;

public enum OrgInvitationStatus
{
    Pending = 1,

    Accepted = 2,

    Revoked = 3,

    Expired = 4,
}

/// <summary>
/// Whether a member of an org can use it (<see cref="OrgMember.Status"/>, AM-01). A deactivated member is refused with
/// 403 <c>member_inactive</c> on every request, immediately (the request tenant reads it without cache), while its
/// CasaZen account and its memberships stay as they are, so the reactivation gives everything back.
/// Persisted as int, explicit values: append-only.
/// </summary>
public enum OrgMemberStatus
{
    Active = 1,
    Deactivated = 2,
}

/// <summary>
/// The role of a person inside an org (<see cref="OrgMember.Role"/>, AM-01). It decides which context memberships
/// the person holds (<see cref="Casazen.Core.Authorization.OrgRoleCatalog"/>), hence what they may do.
/// Persisted as int, explicit values: append-only, never reorder or reuse a value.
/// </summary>
public enum OrgRole
{
    Owner = 1,

    Admin = 2,

    PropertyManager = 3,

    Collaborator = 4,

    Accountant = 5,
}
