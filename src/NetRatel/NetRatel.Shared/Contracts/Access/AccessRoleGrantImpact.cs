namespace NetRatel.Shared.Contracts.Access;

public sealed record AccessRoleGrantImpact(int Total, int GainsAccess, int LosesAccess);

public sealed record AccessRoleChangeImpact(long Revision, AccessRoleGrantImpact Direct, AccessRoleGrantImpact Groups);
