using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// The rule for a subject consenting to a client: the active grant the subject already holds for it
/// takes the union of its scopes and the new ones, and a subject with none gets a new grant. A grant
/// revoked while the consent reads it is not merged into: the consent creates a new one. A grant keeps
/// the resource it was created for, so a consent for another resource is refused with
/// <see cref="GrantResourceConflictException"/> instead of rebinding the grant.
/// </summary>
/// <remarks>
/// A writer on the caller's <see cref="DbUnitOfWork"/>, so a consent can commit with the write that
/// depends on it and roll back with it. It is called inside the work of
/// <see cref="DbUnitOfWork.CommitAsync(Func{CancellationToken, Task}, CancellationToken)"/> and saves
/// the grant there, so a statement that follows in the same transaction can refer to its id. The
/// owner logs the consent through <see cref="LogCommitted"/> once the commit has landed.
/// <para>
/// A lock on the subject and client (<see cref="IOAuthGrantRepository.LockConsentAsync"/>) is held from
/// before the read to the commit, so a consent that waits on another finds the grant it wrote and
/// merges into it. <c>ix_oauth_grants_tenant_client_subject_active</c> is the backstop: no path that
/// takes the lock can reach it.
/// </para>
/// <para>
/// The same call takes the subject's membership lock and reads the membership under it, so a consent
/// from a removed member writes nothing (<see cref="IOAuthGrantRepository.LockConsentAsync"/>).
/// </para>
/// </remarks>
public sealed class GrantConsentService
{
    private readonly ILogger<GrantConsentService> _logger;

    public GrantConsentService(ILogger<GrantConsentService> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Creates the grant, or merges <paramref name="scopes"/> into the active one, on
    /// <paramref name="unit"/>.
    /// </summary>
    /// <param name="unit">The caller's unit of work, inside the work of its commit.</param>
    /// <param name="clientEntityId">The internal id of the client consented to.</param>
    /// <param name="subjectId">The subject granting access.</param>
    /// <param name="scopes">The scopes consented to.</param>
    /// <param name="limitTo24Hours">The latest consent sets whether tokens read only the last 24 hours.</param>
    /// <param name="approvedByDeviceCode">Whether a device-code approval is consenting. Once set it stays set.</param>
    /// <param name="resource">The resource the grant's tokens are addressed to; null for the API. See <see cref="IOAuthGrantRepository.MergeConsentAsync"/>.</param>
    /// <param name="authorizationCodeHash">
    /// The hash of the code this consent is redeemed from; null for a consent with none. A code a
    /// later refusal withdrew (<see cref="StageNarrowingAsync"/>) writes nothing.
    /// </param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>
    /// The consent as written; null when the subject holds no membership of the tenant or the code is
    /// withdrawn, so nothing was written.
    /// </returns>
    public async Task<StagedGrantConsent?> StageAsync(
        DbUnitOfWork unit,
        Guid clientEntityId,
        Guid subjectId,
        IEnumerable<string> scopes,
        bool limitTo24Hours = false,
        bool approvedByDeviceCode = false,
        string? resource = null,
        string? authorizationCodeHash = null,
        CancellationToken ct = default)
    {
        var grants = new OAuthGrantRepository(unit);
        if (!await grants.LockConsentAsync(clientEntityId, subjectId, ct))
            return null;

        // Read under the lock: a refusal that committed after the exchange claimed the code is seen.
        if (authorizationCodeHash is not null
            && !await new OAuthTokenRepository(unit).IsAuthorizationCodeStandingAsync(authorizationCodeHash, ct))
            return null;

        var existingGrant = await grants.FindActiveAsync(clientEntityId, subjectId, ct);

        if (existingGrant != null)
        {
            var updated = await grants.MergeConsentAsync(
                existingGrant.Id, scopes, limitTo24Hours, approvedByDeviceCode, resource, ct);
            if (updated != null)
            {
                await unit.Context.SaveChangesAsync(ct);
                return new StagedGrantConsent(OAuthGrantMapper.ToInfo(updated), Created: false);
            }
        }

        var grantId = await grants.CreateAsync(
            new NewOAuthGrant(
                clientEntityId,
                subjectId,
                OAuthGrantTypes.App,
                scopes.Distinct().OrderBy(s => s).ToList(),
                Label: null,
                TokenHash: null,
                LegacySecretHash: null,
                ExpiresAt: null,
                limitTo24Hours,
                approvedByDeviceCode,
                Resource: resource),
            ct);
        await unit.Context.SaveChangesAsync(ct);
        var grant = await grants.GetAsync(grantId, ct)
            ?? throw new InvalidOperationException($"Grant {grantId} is not readable after its save.");

        return new StagedGrantConsent(OAuthGrantMapper.ToInfo(grant), Created: true);
    }

    /// <summary>
    /// Takes from the subject's standing with a client what an approval of a consent screen declined:
    /// the offered scopes it did not approve. On <paramref name="unit"/>, under the consent lock.
    /// </summary>
    /// <remarks>
    /// Every authorization code of the client and subject is withdrawn, since redeeming one issued
    /// earlier would add the declined scopes back. The active grant for <paramref name="resource"/>
    /// then loses every scope that is, or implies, a declined one, and keeps the rest, a scope the
    /// screen did not offer included. An offered scope the grant did not hold in full declines
    /// nothing from it: the person refused to add it, and what part of it they had allowed before
    /// stays. A grant holds at least one scope, so one that would be left with none takes
    /// <paramref name="granted"/>.
    /// </remarks>
    /// <param name="unit">The caller's unit of work, inside the work of its commit.</param>
    /// <param name="offered">The scopes the consent screen listed.</param>
    /// <param name="approved">The scopes the person ticked.</param>
    /// <param name="granted">The scopes the approval gives, after the approver's own ceiling.</param>
    /// <param name="resource">The resource of the approval; null for the API.</param>
    /// <returns>The grant as narrowed; null when no grant lost a scope.</returns>
    public async Task<OAuthGrantInfo?> StageNarrowingAsync(
        DbUnitOfWork unit,
        Guid clientEntityId,
        Guid subjectId,
        IEnumerable<string> offered,
        IEnumerable<string> approved,
        IReadOnlySet<string> granted,
        string? resource,
        CancellationToken ct = default)
    {
        var approvedAtoms = Scope.Normalize(approved);
        var declined = offered
            .Select(scope => Scope.Normalize([scope]))
            .Select(atoms => (All: atoms, Declined: atoms.Where(a => !Scope.Satisfies(approvedAtoms, a)).ToList()))
            .Where(scope => scope.Declined.Count > 0)
            .ToList();
        if (declined.Count == 0)
            return null;

        var grants = new OAuthGrantRepository(unit);
        if (!await grants.LockConsentAsync(clientEntityId, subjectId, ct))
            return null;

        await new OAuthTokenRepository(unit).WithdrawAuthorizationCodesAsync(clientEntityId, subjectId, ct);

        var existing = await grants.FindActiveAsync(clientEntityId, subjectId, ct);
        if (existing is null || existing.Resource != resource)
            return null;

        var changed = false;
        var narrowed = await grants.NarrowConsentAsync(
            existing.Id,
            held =>
            {
                var heldAtoms = Scope.Normalize(held);
                var withdrawn = declined
                    .Where(scope => scope.All.All(a => Scope.Satisfies(heldAtoms, a)))
                    .SelectMany(scope => scope.Declined)
                    .ToHashSet(StringComparer.Ordinal);
                bool Withdrawn(string atom) => withdrawn.Any(w => Scope.Satisfies(atom, w));

                var kept = held
                    .SelectMany(scope =>
                    {
                        var covers = Scope.Normalize([scope]);
                        return covers.Append(scope).Any(Withdrawn) ? covers.Where(a => !Withdrawn(a)) : [scope];
                    })
                    .Distinct()
                    .Order(StringComparer.Ordinal)
                    .ToList();
                changed = !kept.ToHashSet(StringComparer.Ordinal).SetEquals(held);
                return !changed ? held : kept.Count > 0 ? kept : granted.Order(StringComparer.Ordinal).ToList();
            },
            ct);
        if (narrowed is null || !changed)
            return null;

        await unit.Context.SaveChangesAsync(ct);
        return OAuthGrantMapper.ToInfo(narrowed);
    }

    /// <summary>
    /// Whether the grant no longer covers <paramref name="scopes"/>, read under the consent lock, so
    /// a narrowing still committing is waited for. A code issued with no consent screen is checked
    /// with this once stored: stored before a narrowing, it is withdrawn with the rest; after, this
    /// sees the narrowed grant.
    /// </summary>
    public async Task<bool> StageCoverageCheckAsync(
        DbUnitOfWork unit,
        Guid clientEntityId,
        Guid subjectId,
        IReadOnlySet<string> scopes,
        CancellationToken ct = default)
    {
        var grants = new OAuthGrantRepository(unit);
        if (!await grants.LockConsentAsync(clientEntityId, subjectId, ct))
            return true;

        var grant = await grants.FindActiveAsync(clientEntityId, subjectId, ct);
        if (grant is null)
            return true;

        var held = new HashSet<string>(grant.Scopes, StringComparer.Ordinal);
        return !scopes.All(s => Scope.Satisfies(held, s));
    }

    /// <summary>Writes the audit line of a consent whose unit has committed.</summary>
    public void LogCommitted(StagedGrantConsent consent)
    {
        var grant = consent.Grant;
        _logger.LogInformation(
            "OAuthAudit: {Event} grant_id={GrantId} subject_id={SubjectId} client_entity_id={ClientEntityId} scopes={Scopes}",
            consent.Created ? "grant_created" : "grant_updated",
            grant.Id,
            grant.SubjectId,
            grant.ClientEntityId,
            string.Join(" ", grant.Scopes));
    }
}

/// <summary>A consent written on a unit: the grant it left, and whether the consent created it.</summary>
public sealed record StagedGrantConsent(OAuthGrantInfo Grant, bool Created);
