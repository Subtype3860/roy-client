using Roy.Core.Protocol;

namespace Roy.Core.Channels;

/// <summary>
/// Права ролей канала (AU-02): владелец управляет составом, ролями и ключами;
/// администратор публикует, приглашает и исключает авторов; автор только публикует.
/// </summary>
public static class ChannelRoles
{
    /// <summary>Публиковать могут все три роли.</summary>
    public static bool CanPublish(string? role)
        => role is ManifestRoles.Owner or ManifestRoles.Admin or ManifestRoles.Author;

    /// <summary>Приглашать авторов могут владелец и администратор (AU-03).</summary>
    public static bool CanInvite(string? role)
        => role is ManifestRoles.Owner or ManifestRoles.Admin;

    /// <summary>Исключать авторов могут владелец и администратор (AU-05).</summary>
    public static bool CanExclude(string? role)
        => role is ManifestRoles.Owner or ManifestRoles.Admin;

    /// <summary>Составом и ролями управляет только владелец (AU-02).</summary>
    public static bool CanManageRoles(string? role)
        => role is ManifestRoles.Owner;

    public static bool IsOwner(string? role) => role == ManifestRoles.Owner;

    /// <summary>Допустимая роль по строке; неизвестная роль не даёт прав.</summary>
    public static bool IsKnown(string? role)
        => role is ManifestRoles.Owner or ManifestRoles.Admin or ManifestRoles.Author;
}
