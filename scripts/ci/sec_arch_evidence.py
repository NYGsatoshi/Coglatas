"""Capture sanitized observed SEC-ARCH TRX coverage; this is not a completion attestation."""

from __future__ import annotations

import argparse
from collections import Counter
from contextlib import ExitStack
from datetime import datetime, timedelta, timezone
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import stat
import subprocess
import xml.etree.ElementTree as ET

from ci_safe_xml import parse_xml_bytes
from sec_arch_assembly_binding import capture_assemblies, SIX_ASSEMBLY_SCOPE
from sec_arch_http_theory_cases import THEORY_CASES, case_id

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
MAX_TRX_BYTES = 64 * 1024 * 1024
TRUSTED_TRX_RELATIVE = Path("artifacts/test-results/backend/backend-tests.trx")
SEC17_DEEP_TRX_RELATIVE = Path("artifacts/sec17-deep/sec17-deep.trx")
SEC17_FILE_TRX_RELATIVE = Path("artifacts/sec17-file-policy/sec17-file-policy.trx")
PREFIX = "Coglatas.Tests.SecurityArchitecture."
REPLAY_PREFIX = "Coglatas.Tests.PostgreSql.OutboxReplayPostgreSqlTests."
CATALOG = {
    "SecurityArchitectureApiInventoryTests": {
        "ActualComposedHostInventoryPreservesAnonymousAndProtectedMetadataWithoutAcceptance": 1,
    },
    "SecurityArchitectureApiAuthorizationTests": {
        "EveryComposedProtectedHttpEndpointRejectsAnonymousRequestsAfterValidCsrf": 1,
    },
    "SecurityArchitectureApiCurrentAuthorityTests": {
        "AnonymousBypassHandlersAreClassifiedAndApplicationOwnedAuthenticationStillRejects": 1,
        "PersistedProjectCreateCapabilityChangesDenyRealHttpWithoutCreationEffects": 1,
    },
    "SecurityArchitectureCliTests": {
        "AllTypedSyntheticContractsValidateWithoutServices": 5,
        "InvalidContractsAreRejectedThroughCli": 18,
        "MalformedAndManualPassDocumentsCannotValidate": 9,
        "OutcomeWireNamesRemainCanonicalUppercase": 1,
        "InventoryDiffAcceptsSameScopeAndDeterministicallyRejectsRelaxation": 1,
        "InventoryDiffRejectsRemovedAndUnclassifiedSurfaces": 1,
        "EvidenceCheckAcceptsExecutedSyntheticControlsOnExactCandidate": 1,
        "EvidenceMutationsCannotCreateFalseGreen": 18,
        "ConditionalProductApplicabilityDoesNotExemptIsolatedRuntime": 1,
        "ManualReviewCannotCountAsRuntimePass": 1,
        "InvalidInputDiagnosticsDoNotEchoSensitiveContent": 1,
    },
    "SecurityArchitectureInventoryTests": {
        "ControllerRuntimeAndModelInventoryReportUnclassifiedBoundaries": 1,
        "ActualPostgreSqlInventoryMatchesAllModelTablesAndPreservesUnknownRoleState": 1,
    },
    "SecurityArchitectureRlsTests": {
        "SyntheticOutboxAndAuditRlsRequireContextAndRejectTenantMutationAndBypass": 1,
    },
    "SecurityArchitectureRlsCatalogTests": {
        "DraftPolicyCatalogueCoversTenantColumnsAndParentsAndRejectsStructuralDrift": 1,
    },
    "SecurityArchitectureRlsOperationTests": {
        "MigratedSourceRowsRequireRealPositiveControlsBeforeEveryDraftPolicyDenial": 1,
    },
    "SecurityArchitectureRlsSourceReferenceTests": {
        "FreshMigratedCatalogueIndependentlyBindsEveryNativeSourceAndUnavailableDirectOperation": 1,
        "ActualNativeGuardFunctionAndConstraintMutationsInvalidateRetainedSourceIdentity": 1,
    },
    "SecurityArchitectureRlsSurveyFixtureTests": {
        "SeedBuildsSeparateValidSurveyAndOrdinaryFormGraphs": 1,
    },
    "SecurityArchitectureRlsNativeLifecycleTests": {
        "ActualCanonicalAppendAndPersistenceLifecyclesPreserveImmutableRowsUnderAllDraftPolicies": 1,
        "ActualSecurityStoreTerminalizesOnceWithCurrentAuthorizationAndScopedRuleAppend": 1,
    },
    "SecurityArchitectureRlsTaskRuntimeTests": {
        "ActualTaskRuntimePersistsScopedResultAndAuditAndReauthorizesAfterMaterialization": 1,
        "ActualTaskRuntimeRunReadBetweenTransactionsRetainsMissingContextCompatibilityHold": 1,
    },
    "SecurityArchitectureRlsAuditExportTests": {
        "ActualAuditPackageAdaptersPersistZipAndRecheckCurrentAuthorityBeforeStorage": 1,
        "ActualAuditExportWorkerRetainsGlobalDiscoveryContextCompatibilityHold": 1,
    },
    "SecurityArchitectureRlsFileVersionAdapterTests": {
        "ActualFileUploadRevalidatesCurrentAdmissionAfterStorageBeforeNativeVersionPersistence": 1,
        "ActualFileUploadCompensatesDatabaseFailureButCallerRollbackRetainsStorageCompatibilityHold": 1,
    },
    "SecurityArchitectureRlsDispositionTests": {
        "ParentRetentionCascadeIsDistinctFromForbiddenDirectRuleDeletion": 1,
        "SourceGuardAndConstraintIdentitiesDetectDisabledAndSemanticallyWeakenedDefinitions": 1,
        "TriggerForgingRlsErrorTextAndSqlStateCannotQualifyAsPolicyDenial": 1,
    },
    "SecurityArchitectureRlsRuntimeTests": {
        "RealSerializationConflictRetriesWholeTransactionWithFrozenTenantAndNoPartialWrites": 1,
        "PersistedSessionRevocationStopsRetryBeforeAnotherScopedTransaction": 1,
        "PersistedMembershipRevocationStopsRetryBeforeAnotherScopedTransaction": 1,
        "ValidatedCookieAndCurrentMembershipBindIsolatedEfAndRawSqlTransactions": 1,
        "ActualOutboxRepositoryRunsUnderBoundedSyntheticWorkerAndExposesUnscopedAndMutableContextLimits": 1,
    },
    "SecurityArchitectureRlsRecoveryTests": {
        "FailedAllTablePreparationRollsBackEveryRowGuardPolicyGrantAndRole": 1,
        "SuccessfulPreparationAndFailedThenSuccessfulRecoveryPreserveAllMigratedDataAndNativeGuards": 1,
        "LiveRecoveryGuardsDetectMissingPoliciesBroadGrantsBypassAndPolicyWeakening": 1,
        "CommittedIncompleteRecoveryAndChangedRowsCannotMatchTheOriginalIdentity": 1,
    },
    "SecurityArchitectureRlsAdapterTests": {
        "ActualRawAdaptersUseOwnedContextAndPreserveRollbackBeforeForeignScopeNegatives": 1,
        "ActualAnnouncementAndDigestClaimAdaptersRespectBoundedWorkerContextAndCurrentClaimTokens": 1,
        "ActualAuditQueueAndStaleRecoveryMethodsRequireOwnedContextAndPreserveForeignJobs": 1,
    },
    "SecurityArchitectureRlsComposedHostTests": {
        "ActualWebEfWorkspaceMutationAndStagedAuditAreAtomicAcrossRlsDenialAndCurrentMembershipChange": 1,
        "SelectedComposedHostProbeRequiresExplicitTestEnvironmentAndHasNoDisabledRegistration": 1,
        "ActualWebPasswordLoginAndSelectedWorkspaceReadDistinguishPostAuthRlsFromPreAuthCompatibility": 1,
        "ActualWebRawPreferenceMutationRollsBackOnExceptionAndRevokedSessionNeverStartsScopedAction": 1,
        "CurrentCookieMembershipReadFailsBeforePostAuthContextWhenDraftMembershipRlsIsInstalled": 1,
        "ActualTaskContextPrototypeRequiresExplicitTestEnvironmentAndIsAbsentWhenDisabled": 1,
        "ActualWebCurrentV3TaskRequestInvokesRuntimeWithOwnedTransactionsAndCurrentProjectAuthority": 1,
        "ActualWebFileUploadAndNativeVersionReadUseAuthenticatedSelectedTenantContext": 1,
        "RevokedActualWebCookieCannotReachFileActionAndRetainsExactPreAuthAuditRlsCompatibilityHold": 1,
        "ActualWebFilePersistenceFailureCompensatesStorageButOuterRollbackRetainsBlobHold": 1,
        "ActualWebFileSharingRechecksCurrentManagementAndExpectedVersionWithoutEffects": 1,
        "ActualWebFileSharingRechecksCurrentRecipientAndRecordedWorkspaceOrProjectBoundary": 1,
    },
    "SecurityArchitectureOutboxReplayTransportTests": {
        "ActualReplayServiceDeliversOriginalEventAndCurrentGrantRevocationHasNoTransportOrAuditEffects": 1,
    },
    "SecurityArchitectureSpecRegistryTests": {
        "AllCanonicalFamiliesSupportSyntheticAllocationWithoutCreatingRequirements": 6,
        "AllocationHistoryAndVersionGovernanceCannotBeBypassed": 4,
        "CliReadsPinnedGitSourceFromCleanSyntheticRepositoryAndRejectsForgedApprovalField": 1,
        "DeliberateInvalidRegistryFixturesAreRejectedDeterministically": 27,
        "ExactExplicitAnchorMustExistOnlyOnce": 1,
        "ExecutionLinksCannotConflateMissingSkippedOrAnotherCandidateWithPass": 11,
        "MissingStaleAndSemanticallyChangedVerifierBindingsFail": 17,
        "OversizeImmutableGitBlobIsRejectedWithoutUnboundedSourceAllocation": 1,
        "RetiredHistoryIsPreservedAndCannotBeReallocated": 1,
        "SharedVerifierRetainsDistinctPerObligationExecutionLinks": 1,
        "TraceabilityReportsSeparateStructuralLinksExecutionAndManualAuthority": 1,
        "VersionedSyntheticRegistryValidatesWithoutGrantingNormativeAuthority": 1,
        "SourceDigestAndStatementMustUseTheSameReadSnapshot": 1,
        "VerifierDigestAndDeclarationMustUseTheSameReadSnapshot": 1,
        "OversizedOtherwiseValidCliDocumentCannotBeAcceptedOrEchoed": 1,
        "TraceabilityMustPreserveIndependentlySuppliedAllocationHistory": 3,
        "ValidRetainedBaselineMayUseAnEarlierImmutableSourceRevision": 1,
        "MalformedRetainedBaselineCannotEstablishHistoryIntegrity": 12,
    },
    "SecurityArchitectureSpecEvidenceAccountingTests": {
        "StructurallyBoundSyntheticLinkHasExplicitMetadataOnlyPassingCount": 1,
        "SevenSyntheticExecutionLinksCannotApproveFortyOneMappings": 1,
        "UnsupportedEvidenceSchemaCannotRetainPassingLinkCredit": 3,
        "InvalidStructuralBindingsCannotKeepSelfReportedPassingLinkCredit": 8,
    },
    "SecurityArchitectureOwnerReviewTests": {
        "ForgedUnscopedAndStaleReviewAuthorityCannotQualify": 18,
        "LiveReviewAdapterRequiresScopedOwnerReviewAndIndependentExactArtifactBytes": 1,
        "LocalApprovalDocumentCannotReplaceLiveAuthority": 1,
        "ReviewCliRejectsChangedMappingBytesBeforeAnyAuthorityRequest": 1,
    },
    "SecurityArchitectureWaveOneTests": {
        "InventoryChangesExposeSpecificOwnerReviewDiagnostics": 10,
        "FabricatedRuntimePassRemainsStructurallyValidAndSecurityUnverified": 1,
        "CliRejectsImplicitOrNonUtcValidationTime": 5,
        "StableIdentityAndTypedAudienceCannotHideUnboundedSuffixes": 3,
        "ActiveContractCannotHideMalformedOptionalApprovalReference": 1,
        "NonFlagsEnumCannotAcceptCompositeNamesAsAnotherDefinedValue": 1,
        "RegisteredFamiliesHaveBoundedSyntheticContractAndRegistrySupport": 3,
        "RegistryIdentityAndDigestPatternsRejectTrailingNewlines": 4,
        "HistoryAwareInventoryRetainsBaselineAndRequiresReviewForAppend": 5,
        "EvidenceDigestAndCandidateMustMatchTheEntireValue": 3,
        "PinnedEvidenceCannotSurviveChangedContractScope": 3,
        "InvalidRepositoryRootsProduceSanitizedCliDiagnostics": 2,
        "OptionalMitigationReferencesPreserveLegacySerialization": 1,
        "InvalidMitigationReferencesCannotValidate": 6,
        "MitigationReferenceChangesRequireExplicitInventoryReview": 1,
        "ContractJsonRejectsHostDependentAndNonUtcTimestamps": 8,
        "ExplicitUtcJsonPreservesDefaultTimestampSerializationAndNullableValues": 1,
    },
    "SecurityArchitectureParentRlsTests": {
        "SnapshotItemsRequireVisibleParentForReadAndEveryMutation": 1,
        "TextTenantJournalPreservesAppendOnlyRulesAndDistinguishesTriggerFromRlsDenial": 1,
    },
    "SecurityArchitectureServiceTests": {
        "RealTlsServiceRejectsInvalidIdentityAndScopeWithoutEffects": 10,
        "RealTlsListenerRejectsPlainHttpAndWrongCertificateTrust": 1,
        "DestinationAndNetworkFixtureDetectsBroadOrUnintendedRules": 1,
    },
    "SecurityArchitectureSignalRTests": {
        "ProductTransportRejectsUnapprovedOriginsWithAuthenticatedLiveControls": 1,
        "ProductTransportApprovedOriginRetainsSessionAndResourceAuthorization": 1,
        "ProductTransportRejectsForeignSubscriptionsAndDeliveryWithLiveControls": 1,
        "ProductTransportReauthorizesRevokedConversationAndReplayedEvents": 1,
        "WorkspaceScopedDirectReauthorizesDelayedDeliveryReplayAndReconnect": 1,
        "ProductTransportSessionInvalidationPreventsDelayedDeliveryAndReconnect": 1,
        "ProductTransportExpiredSessionPreventsDelayedDeliveryAndReconnect": 1,
        "ProductTransportPreservesReadButRejectsPostingAfterRoleDowngrade": 1,
        "ProductTransportReconnectUsesCurrentHttpCatchUpAuthority": 1,
        "ProductTransportTenantCookieSwitchCannotRetargetExistingOrNewSubscriptions": 1,
    },
    "SecurityArchitectureSignalREventTests": {
        "EveryDeclaredEventHasLiveTenantAndCurrentMembershipControls": 1,
        "ProjectAndWorkspaceUnsubscriptionOnlyRemovesCallingConnection": 1,
        "SameTenantHiddenResourcesRejectSubscriptionAndDeliveryWithLivePeers": 1,
        "CurrentResourceReadChangesPreventEveryApplicableCatalogueDeliveryAndRestore": 1,
    },
    "SecurityArchitectureFilePolicyTransportTests": {
        "ActualWorkspaceFileSharingPolicyReauthorizesEstablishedAndFreshTransportAndReplay": 1,
    },
    "SecurityArchitectureSignalRDeepChurnTests": {
        "ConcurrentIndependentDirectScopeTransitionsReauthorizeEveryBoundedReconnectCycle": 1,
    },
    "SecurityArchitectureSignalRReadOnlyReconnectTests": {
        "ReadOnlyReconnectRetainsReadsButDeniesThreadWriteUntilCurrentRoleRestoration": 1,
    },
    "SecurityArchitectureSignalRProducerTests": {
        "ActualMessagingHttpProducersReauthorizeCurrentResourceWithoutMutationEffects": 1,
    },
    "SecurityArchitectureDomainProducerTests": {
        "ActualProjectTaskFileAndAuthorizationProducersUseCurrentHttpAuthority": 1,
        "ActualAnnouncementAndNotificationProducersPreserveRecipientAndResourceAuthority": 1,
    },
    "SecurityArchitectureWorkerProducerTests": {
        "ActualRegisteredAnnouncementWorkerRechecksAuthorAndAudienceBeforePublication": 1,
        "ActualRegisteredDeadlineWorkerUsesOptInAndCurrentWorkspaceRecipientAuthority": 1,
    },
}
EXPECTED = {PREFIX + group + "." + method: count
            for group, methods in CATALOG.items() for method, count in methods.items()}
EXPECTED.update({REPLAY_PREFIX + method: 1 for method in (
    "CurrentTenantCapabilityReplaysOriginalEventAndPersistsReasonInSameTransaction",
    "PersistedRevocationsScopeAndIdentityChangesDenyWithoutEventOrAuditEffects",
    "PersistedWorkerClaimCannotBeRewoundByAnEarlierTrackedReplayState",
    "RequiredAuditFailureRollsBackTheRepositoryImmediateSave",
    "AuthorizationRevokedWhileWaitingForEventLockDeniesWithoutReplayEffects",
    "CurrentCapabilityReadDoesNotReusePreviouslyTrackedWorkspaceState",
)})
REUSED_HTTP_METHODS = (
    "TaskDetailHttpContractUsesCanonicalRoutesSafeErrorsAndBoundedAggregate",
    "TaskActivityHttpContractIsIndependentBoundedStableAndFailClosed",
    "RevokedTaskCommentAuthorReceivesSafeForbiddenForCanonicalUpdateAndDelete",
    "CommunicationBodiesStayParticipantScopedAndDeniedResponsesAreGeneric",
    "PrivateWorkspaceSharingReauthorizesApiReadsAndDoesNotLeakProtectedSharingMetadata",
    "FileMetadataAndDeniedResponsesDoNotExposeStorageIdentifiers",
    "WorkspaceFileDeleteCapabilityAndDirectMutationRemainOwnerScoped",
    "MessageThreadAuthorityRequiresReadPostAndCreateThreadWithoutLeakingSummary",
    "ProjectCreateOptionsFailClosedAfterMembershipOrWorkspaceDeactivation",
    "CanonicalTaskCreateRoutesResolveThroughTheInProcessHostAndPreserveSafeTenantBoundaries",
    "MessageFollowUpsArePrivateIdempotentReauthorizedAndDoNotMutateReadState",
    "ParticipantStateDeniesNonParticipantsRemovedParticipantsAndCrossConversationCursors",
    "AuthenticatedHttpRequestsStayTenantScopedAcrossCoreWorkflows",
    "CommunicationEditDeleteReportAndLockStayParticipantBoundedAndMetadataOnly",
    "PublicChannelOrdinaryReadsRecheckCurrentWorkspaceMembership",
    "PrivateChannelOrdinaryReadsRecheckCurrentWorkspaceMembership",
    "PlanningProjectAndSubresourcesAreNotDisclosedBeyondProjectMembership",
    "AuthenticatedHttpNotificationsStayUserAndTenantScoped",
)
EXPECTED.update({"Coglatas.Tests.Tenancy.HttpTenantIsolationTests." + method: 1 for method in REUSED_HTTP_METHODS})
EXPECTED.update({method: len(cases) for method, cases in THEORY_CASES.items()})


def digest(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def instant(value: str) -> datetime:
    result = datetime.fromisoformat(value.replace("Z", "+00:00"))
    if result.tzinfo is None:
        raise ValueError("Execution timestamp has no offset.")
    return result.astimezone(timezone.utc)


def trusted_execution_trx(root: Path, candidate: Path, expected: Path = TRUSTED_TRX_RELATIVE) -> Path:
    """Check that a requested CLI file is exactly a registered producer's TRX."""
    if expected not in (TRUSTED_TRX_RELATIVE, SEC17_DEEP_TRX_RELATIVE, SEC17_FILE_TRX_RELATIVE):
        raise ValueError("Unsupported execution evidence producer.")
    # CLI paths must be admitted lexically before any filesystem resolution:
    # never stat or resolve an unrelated user-selected path.
    try:
        repository = root.resolve(strict=True)
    except RuntimeError:
        raise ValueError("Execution evidence path resolution failed.") from None
    trusted = repository / expected
    requested = candidate if candidate.is_absolute() else Path.cwd() / candidate
    if Path(os.path.normpath(os.fspath(requested))) != trusted:
        raise ValueError("Execution evidence does not match the trusted backend report.")
    # Resolve only the source-owned canonical candidate, rejecting symlink
    # redirection. Pinned openat traversal subsequently closes the POSIX race.
    try:
        if trusted.resolve(strict=True) != trusted:
            raise ValueError("Execution evidence producer path is not canonical.")
    except RuntimeError:
        raise ValueError("Execution evidence path resolution failed.") from None
    return trusted


def read_execution_trx(path: Path, *, dir_fd: int | None = None) -> bytes:
    """Read one unchanged bounded regular file before any XML interpretation."""
    def identity(info):
        return (info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, info.st_ctime_ns)

    def bounded_regular(info):
        return stat.S_ISREG(info.st_mode) and 0 <= info.st_size <= MAX_TRX_BYTES

    before = (path.lstat() if dir_fd is None else
              os.stat(path.name, dir_fd=dir_fd, follow_symlinks=False))
    if not bounded_regular(before):
        raise ValueError("Execution evidence must be a bounded regular file.")
    # Reject special-file replacements without blocking, then verify the opened
    # descriptor rather than trusting the preceding path check.
    flags = os.O_RDONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_NONBLOCK", 0) | getattr(os, "O_NOFOLLOW", 0)
    descriptor = (os.open(path, flags) if dir_fd is None else
                  os.open(path.name, flags, dir_fd=dir_fd))
    with os.fdopen(descriptor, "rb") as source:
        opened = os.fstat(source.fileno())
        if not bounded_regular(opened) or identity(opened) != identity(before):
            raise ValueError("Execution evidence changed before reading.")
        data = source.read(opened.st_size + 1)
        after = os.fstat(source.fileno())
        if (not bounded_regular(after) or identity(after) != identity(opened) or
                len(data) != opened.st_size):
            raise ValueError("Execution evidence changed while reading.")
    return data



def read_trusted_execution_trx(root: Path, expected: Path) -> bytes:
    """Anchor canonical producer-directory traversal against ancestor replacement."""
    if expected not in (TRUSTED_TRX_RELATIVE, SEC17_DEEP_TRX_RELATIVE, SEC17_FILE_TRX_RELATIVE):
        raise ValueError("Unsupported execution evidence producer.")
    repository = root.resolve(strict=True)
    if os.name != "posix":
        # Junction and ancestor-symlink substitutions cannot be pinned with
        # a portable path-based open. Deny all native capture until a verified
        # handle-relative Windows reader is available.
        raise ValueError("Trusted execution evidence directory handles are unavailable.")
    if (not hasattr(os, "O_DIRECTORY") or not hasattr(os, "O_NOFOLLOW") or
            os.open not in os.supports_dir_fd or os.stat not in os.supports_dir_fd):
        raise ValueError("Trusted execution evidence directory handles are unavailable.")
    directory_flags = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
    with ExitStack() as stack:
        parent_fd = os.open(repository, directory_flags)
        stack.callback(os.close, parent_fd)
        for component in expected.parts[:-1]:
            child_fd = os.open(component, directory_flags, dir_fd=parent_fd)
            stack.callback(os.close, child_fd)
            parent_fd = child_fd
        return read_execution_trx(Path(expected.name), dir_fd=parent_fd)


def optional_trusted_execution_digest(root: Path, candidate: Path, expected: Path) -> str | None:
    """Only hash a canonical, bounded, unchanged producer report."""
    try:
        trusted_execution_trx(root, candidate, expected)
        return digest(read_trusted_execution_trx(root, expected))
    except (OSError, ValueError):
        # Invalid paths, unreadable reports and changed files never yield a digest.
        return None


def closed_sec17_execution_summary(
        candidate: str, trx: Path, root: Path, expected: Path, verifier_id: str) -> dict:
    """Build the shared closed SEC-17 receipt without reading untrusted input."""
    identifiers = {
        SEC17_DEEP_TRX_RELATIVE: "SEC-17-BOUNDED-DEEP-EXECUTION",
        SEC17_FILE_TRX_RELATIVE: "SEC-17-FILE-POLICY-EXECUTION",
    }
    if identifiers.get(expected) != verifier_id:
        raise ValueError("Unsupported SEC-17 evidence producer.")
    return {
        "schemaVersion": 1, "verifierId": verifier_id,
        "candidateSha": candidate if re.fullmatch(r"[a-f0-9]{40}", candidate) else None,
        "outcome": "ERROR", "selectionStatus": "NO_VALID_NATIVE_EXECUTION",
        "diagnostic": "INVALID_OR_UNAVAILABLE_EXECUTION_EVIDENCE",
        "executionDigest": optional_trusted_execution_digest(root, trx, expected),
        "requiredCaseCount": 1, "observedCaseCount": None,
        "contractCompletion": "UNVERIFIED", "trustedAttestation": "UNVERIFIED", "ownerApproval": None,
        "runId": os.environ.get("GITHUB_RUN_ID", "LOCAL"),
        "runAttempt": os.environ.get("GITHUB_RUN_ATTEMPT", "1"),
    }


def observed_trx(
    data: bytes, now: datetime, expected_methods: dict[str, int] | None = None,
    *, required_result_count: int | None = None,
) -> dict:
    expected = EXPECTED if expected_methods is None else expected_methods
    if not expected or any(not isinstance(count, int) or count <= 0 for count in expected.values()):
        raise ValueError("Expected verifier catalogue invalid.")
    if len(data) > MAX_TRX_BYTES or re.search(br"<!\s*(?:DOCTYPE|ENTITY)\b", data, re.I):
        raise ValueError("Unbounded or unsupported XML input.")
    root = parse_xml_bytes(data)
    if root.tag != "{" + NS["t"] + "}TestRun":
        raise ValueError("Unsupported TRX namespace.")
    times = root.find("t:Times", NS)
    if times is None:
        raise ValueError("Execution times missing.")
    start, finish = instant(times.attrib["start"]), instant(times.attrib["finish"])
    if not start <= finish <= now + timedelta(minutes=5) or start < now - timedelta(hours=24):
        raise ValueError("Execution times are stale or inconsistent.")
    definitions = {}
    for definition in root.findall("t:TestDefinitions/t:UnitTest", NS):
        identity = definition.attrib["id"]
        if identity in definitions:
            raise ValueError("Duplicate test definition.")
        method, execution = definition.find("t:TestMethod", NS), definition.find("t:Execution", NS)
        if method is None or execution is None:
            raise ValueError("Test identity missing.")
        definitions[identity] = (method.attrib["className"] + "." + method.attrib["name"],
                                 execution.attrib["id"], definition.attrib["name"])
    results = root.findall("t:Results/t:UnitTestResult", NS)
    counters = root.find("t:ResultSummary/t:Counters", NS)
    if counters is None or int(counters.attrib["total"]) != len(results) or not results:
        raise ValueError("TRX counters disagree with observed results.")
    if required_result_count is not None and len(results) != required_result_count:
        raise ValueError("TRX result count differs from the dedicated execution selection.")
    observed = Counter(item.attrib["outcome"] for item in results)
    if (int(counters.attrib["passed"]) != observed["Passed"] or
            int(counters.attrib["failed"]) != observed["Failed"] or
            int(counters.attrib["executed"]) != observed["Passed"] + observed["Failed"]):
        raise ValueError("TRX execution counters disagree.")
    rows, seen, case_names = [], set(), set()
    for result in results:
        identity, execution = result.attrib["testId"], result.attrib["executionId"]
        if identity in seen or identity not in definitions:
            raise ValueError("Missing or duplicate execution identity.")
        seen.add(identity)
        method, definition_execution, name = definitions[identity]
        if execution != definition_execution or result.attrib["testName"] != name:
            raise ValueError("Execution identity disagrees with definition.")
        if expected_methods is None and not method.startswith((PREFIX, REPLAY_PREFIX)) and method not in expected:
            continue
        if expected_methods is not None and method not in expected:
            continue
        if method not in expected or name in case_names or not (name == method or name.startswith(method + "(")):
            raise ValueError("Unclassified or duplicate SEC-ARCH test case.")
        case_names.add(name)
        finite_case = case_id(method, name) if method in THEORY_CASES else None
        case_start, case_finish = instant(result.attrib["startTime"]), instant(result.attrib["endTime"])
        if not start <= case_start <= case_finish <= finish:
            raise ValueError("Case timestamp disagrees with execution.")
        outcome = {"Passed": "PASS", "Failed": "FAIL", "NotExecuted": "UNVERIFIED"}.get(result.attrib["outcome"], "ERROR")
        row = {"method": method, "caseDigest": digest(name.encode()), "outcome": outcome}
        if finite_case is not None:
            row["verifierCaseId"] = finite_case
        rows.append(row)
    coverage = Counter(row["method"] for row in rows)
    missing = sorted(method for method, count in expected.items() if coverage[method] != count)
    outcome = "FAIL" if any(row["outcome"] == "FAIL" for row in rows) else (
        "ERROR" if any(row["outcome"] == "ERROR" for row in rows) else (
            "UNVERIFIED" if missing or any(row["outcome"] != "PASS" for row in rows) else "PASS"))
    return {"startedAtUtc": start.isoformat(), "completedAtUtc": finish.isoformat(),
            "outcome": outcome, "requiredCaseCount": sum(expected.values()),
            "observedCaseCount": len(rows), "missingMethods": missing,
            "cases": sorted(rows, key=lambda row: (row["method"], row["caseDigest"]))}


def reconcile_identity(receipt: dict, sha: str, environment: str, run_id: str, attempt: str) -> None:
    if (not re.fullmatch(r"[a-f0-9]{40}", sha) or not re.fullmatch(r"[a-f0-9]{64}", environment) or
            receipt["candidateSha"] != sha or receipt["environmentFingerprint"] != environment or
            receipt["runId"] != run_id or receipt["runAttempt"] != attempt or
            receipt["buildStampMatchesCandidate"] is not True):
        raise ValueError("Candidate, environment, execution or build binding mismatch.")


def capture(root: Path, trx: Path, sha: str, now: datetime, environment: dict) -> dict:
    def git(*args: str) -> str:
        return subprocess.check_output(["git", "-C", str(root), *args], text=True).strip()
    if not re.fullmatch(r"[a-f0-9]{40}", sha) or git("rev-parse", "HEAD") != sha or git("status", "--porcelain"):
        raise ValueError("Expected candidate requires an exact clean checkout.")
    stamp = root / "artifacts/ci/dotnet-build-sha"
    binding = stamp.is_file() and stamp.read_text().strip() == sha
    if (stamp.is_file() and not binding) or (os.environ.get("GITHUB_ACTIONS") == "true" and not binding):
        raise ValueError("Required build stamp missing or mismatched.")
    assemblies = capture_assemblies(root)
    trusted_execution_trx(root, trx)
    data = read_trusted_execution_trx(root, TRUSTED_TRX_RELATIVE)
    observed = observed_trx(data, now)
    report = {"schemaVersion": 2, "verifierId": "SEC-ARCH-EXECUTION-COVERAGE", "verifierVersion": "2",
              "assemblyBindingScope": SIX_ASSEMBLY_SCOPE,
              "candidateSha": sha, "buildStampMatchesCandidate": binding,
              "sourceBinding": "UNVERIFIED_PENDING_TRUSTED_ARTIFACT_RECONCILIATION",
              "environmentFingerprint": digest(json.dumps(environment, sort_keys=True).encode()),
              "environment": environment, "executionDigest": digest(data), "assemblyDigests": assemblies,
              "runId": os.environ.get("GITHUB_RUN_ID", "LOCAL"), "runAttempt": os.environ.get("GITHUB_RUN_ATTEMPT", "1"),
              "testIdentityCategory": "SEC02_SYNTHETIC", "evidenceClass": "Runtime",
              "observedExecution": observed, "qualification": "REPRESENTATIVE_ADVISORY",
              "preAvaloniaVerdict": "PRE-AVALONIA SEC-ARCH: BLOCKED",
              "trustedAttestation": "UNVERIFIED", "ownerApproval": None,
              "limits": ["Build stamp and job metadata need independent trusted artifact/run reconciliation.",
                         "Observed tests do not qualify complete endpoint/event/table/role/operation coverage.",
                         "Six assembly hashes include the copied verifier and matching loaded product dependencies; hosted bytes remain unreconciled.",
                         "Initial mapping, concrete policies and product activation require separate owner approval.",
                         "This receipt cannot close #842/#614 or promote a gate."]}
    if git("rev-parse", "HEAD") != sha or git("status", "--porcelain"):
        raise ValueError("Candidate changed during capture.")
    return report


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--candidate-sha", required=True)
    parser.add_argument("--trx", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[2]
    environment = {"system": platform.system(), "architecture": platform.machine(),
                   "dotnetSdk": subprocess.check_output(["dotnet", "--version"], text=True).strip(),
                   "postgresImage": "UNVERIFIED", "fixture": "SEC02_SYNTHETIC"}
    container = os.environ.get("SEC_ARCH_POSTGRES_CONTAINER")
    if container:
        image_id = subprocess.check_output(["docker", "inspect", "--format", "{{.Image}}", container], text=True).strip()
        if not re.fullmatch(r"sha256:[a-f0-9]{64}", image_id):
            raise ValueError("PostgreSQL image fingerprint invalid.")
        environment["postgresImage"] = image_id
    report = capture(root, args.trx, args.candidate_sha, datetime.now(timezone.utc), environment)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    with args.output.open("x", encoding="utf-8", newline="\n") as destination:
        destination.write(json.dumps(report, indent=2) + "\n")
    print("SEC-ARCH observed execution: " + report["observedExecution"]["outcome"] + "; pre-Avalonia BLOCKED")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except (ValueError, KeyError, OSError, ET.ParseError, subprocess.CalledProcessError):
        # Never echo input paths, raw XML, environment values or exception contents.
        print("SEC-ARCH evidence capture ERROR: invalid or unavailable execution inputs.")
        raise SystemExit(1)
