namespace Coglatas.Infrastructure.Persistence.Migrations;

internal static class AqResponseCapacityCutoverSql
{
    internal const string InstallFence = """
        DO $guard$
        BEGIN
            -- Both migrations are pending on Product Main. If the interim
            -- implementation has already accepted responses, its counters
            -- cannot prove which accepted rows they covered.
            IF EXISTS (SELECT 1 FROM public.survey_campaigns
                WHERE "ResponseCapacityHistoryReconciled" OR "AcceptedResponseCount" <> 0 OR "ResponseLimit" IS NOT NULL)
                OR EXISTS (SELECT 1 FROM public.survey_targets
                WHERE "ResponseCapacityHistoryReconciled" OR "AcceptedResponseCount" <> 0 OR "ResponseLimit" IS NOT NULL)
            THEN
                RAISE EXCEPTION 'Interim AQ response capacity data requires reconciliation before installing the writer fence.'
                    USING ERRCODE = '23514';
            END IF;
        END
        $guard$;

        CREATE FUNCTION public.aq_consume_response_capacity() RETURNS trigger
        LANGUAGE plpgsql SET search_path = pg_catalog, public AS $function$
        BEGIN
            IF TG_OP = 'UPDATE' THEN
                IF NEW."ResponseCapacityAccounted" IS DISTINCT FROM OLD."ResponseCapacityAccounted" THEN
                    RAISE EXCEPTION 'The AQ acceptance accounting marker is immutable.' USING ERRCODE = '23514';
                END IF;
                RETURN NEW;
            END IF;

            IF NOT NEW."ResponseCapacityAccounted" THEN
                RAISE EXCEPTION 'AQ survey admission requires the capacity-aware application writer.' USING ERRCODE = '23514';
            END IF;

            UPDATE public.survey_campaigns AS campaign
            SET "AcceptedResponseCount" = campaign."AcceptedResponseCount" + 1
            FROM public.survey_targets AS target
            WHERE target."Id" = NEW."SurveyTargetId" AND target."TenantId" = NEW."TenantId"
                AND campaign."Id" = target."CampaignId" AND campaign."TenantId" = target."TenantId"
                AND (campaign."ResponseLimit" IS NULL OR campaign."AcceptedResponseCount" < campaign."ResponseLimit");
            IF NOT FOUND THEN
                RAISE EXCEPTION 'AQ submission has no available campaign capacity.' USING ERRCODE = '23514';
            END IF;

            UPDATE public.survey_targets AS target
            SET "AcceptedResponseCount" = target."AcceptedResponseCount" + 1
            WHERE target."Id" = NEW."SurveyTargetId" AND target."TenantId" = NEW."TenantId"
                AND (target."ResponseLimit" IS NULL OR target."AcceptedResponseCount" < target."ResponseLimit");
            IF NOT FOUND THEN
                RAISE EXCEPTION 'AQ submission has no available target capacity.' USING ERRCODE = '23514';
            END IF;
            RETURN NEW;
        END
        $function$;

        CREATE TRIGGER aq_submission_consume_response_capacity
            AFTER INSERT ON public.form_submissions FOR EACH ROW
            WHEN (NEW."SurveyTargetId" IS NOT NULL)
            EXECUTE FUNCTION public.aq_consume_response_capacity();

        CREATE TRIGGER aq_submission_preserve_response_capacity_marker
            BEFORE UPDATE OF "ResponseCapacityAccounted" ON public.form_submissions FOR EACH ROW
            EXECUTE FUNCTION public.aq_consume_response_capacity();
        """;

    internal static string InstallReconciliation(bool maintenanceSchema) => $$"""
        CREATE FUNCTION {{(maintenanceSchema ? "aq_maintenance" : "public")}}.aq_reconcile_response_capacity(
            p_tenant_id uuid, p_history_reference uuid, p_erased_targets jsonb DEFAULT '{}'::jsonb)
        RETURNS text LANGUAGE plpgsql SET search_path = pg_catalog, public AS $function$
        DECLARE
            target_counts jsonb;
            locked_campaign_ids uuid[];
            locked_target_ids uuid[];
            invalid_history boolean;
            historical_count bigint;
            history_digest text;
            changed_targets integer;
            changed_campaigns integer;
        BEGIN
            IF current_user IS DISTINCT FROM (SELECT pg_get_userbyid(relowner)
                FROM pg_class WHERE oid = 'public.survey_campaigns'::regclass) THEN
                RAISE EXCEPTION 'AQ capacity reconciliation requires the database owner role.' USING ERRCODE = '42501';
            END IF;

            IF p_tenant_id IS NULL OR p_tenant_id = '00000000-0000-0000-0000-000000000000'::uuid
                OR p_history_reference IS NULL
                OR p_history_reference = '00000000-0000-0000-0000-000000000000'::uuid
                OR jsonb_typeof(p_erased_targets) IS DISTINCT FROM 'object' THEN
                RAISE EXCEPTION 'AQ reconciliation requires a tenant and a reviewed history reference.' USING ERRCODE = '22023';
            END IF;

            -- Fence acceptance in every affected campaign before touching any
            -- target. The normal writer locks one campaign before its target.
            SELECT array_agg("Id") INTO locked_campaign_ids FROM (
                SELECT "Id" FROM public.survey_campaigns
                WHERE "TenantId" = p_tenant_id ORDER BY "Id" FOR NO KEY UPDATE) AS locked_campaigns;
            SELECT array_agg("Id") INTO locked_target_ids FROM (
                SELECT "Id" FROM public.survey_targets
                WHERE "TenantId" = p_tenant_id AND "CampaignId" = ANY(locked_campaign_ids)
                ORDER BY "Id" FOR NO KEY UPDATE) AS locked_targets;

            IF NOT EXISTS (SELECT 1 FROM public.survey_campaigns
                WHERE "TenantId" = p_tenant_id AND "Id" = ANY(locked_campaign_ids)
                    AND NOT "ResponseCapacityHistoryReconciled")
                AND NOT EXISTS (SELECT 1 FROM public.survey_targets
                WHERE "TenantId" = p_tenant_id AND "Id" = ANY(locked_target_ids)
                    AND NOT "ResponseCapacityHistoryReconciled") THEN
                RETURN 'alreadyReconciled';
            END IF;

            WITH legacy_audit AS MATERIALIZED (
                SELECT audit."Id", audit."EntityId", audit."EntityType"
                FROM public.audit_logs AS audit
                WHERE audit."TenantId" = p_tenant_id AND audit."Action" = 'AqPublicSurveySubmitted'
                    AND audit."MetadataJson" ->> 'responseCapacityAccounting' IS DISTINCT FROM 'v1'
            ), legacy_assignments AS MATERIALIZED (
                SELECT audit."Id" AS audit_id, audit."EntityId", audit."EntityType",
                    submission."Id" AS submission_id,
                    CASE WHEN submission."Id" IS NULL THEN erased."Id"
                         WHEN NOT submission."ResponseCapacityAccounted" THEN submission."SurveyTargetId" END AS target_id
                FROM legacy_audit AS audit
                LEFT JOIN public.form_submissions AS submission
                    ON submission."Id" = audit."EntityId" AND submission."TenantId" = p_tenant_id
                LEFT JOIN public.survey_targets AS erased
                    ON erased."TenantId" = p_tenant_id
                    AND erased."Id"::text = p_erased_targets ->> audit."Id"::text
            ), counts AS (
                SELECT target_id, count(*) AS accepted
                FROM legacy_assignments WHERE target_id IS NOT NULL GROUP BY target_id
            )
            SELECT
                EXISTS (SELECT 1 FROM legacy_assignments
                    WHERE "EntityId" IS NULL OR "EntityType" <> 'FormSubmission' OR target_id IS NULL)
                OR EXISTS (SELECT 1 FROM legacy_audit GROUP BY "EntityId" HAVING count(*) <> 1)
                OR EXISTS (SELECT 1 FROM public.form_submissions AS submission
                    WHERE submission."TenantId" = p_tenant_id AND submission."SurveyTargetId" IS NOT NULL
                        AND NOT submission."ResponseCapacityAccounted"
                        AND NOT EXISTS (SELECT 1 FROM legacy_audit WHERE "EntityId" = submission."Id"))
                OR EXISTS (SELECT 1 FROM jsonb_object_keys(p_erased_targets) AS mapped(audit_key)
                    WHERE NOT EXISTS (SELECT 1 FROM legacy_assignments
                        WHERE audit_id::text = mapped.audit_key AND submission_id IS NULL AND target_id IS NOT NULL)),
                coalesce((SELECT jsonb_object_agg(target_id, accepted) FROM counts), '{}'::jsonb),
                (SELECT count(*) FROM legacy_assignments),
                encode(sha256(convert_to(coalesce((SELECT jsonb_object_agg(audit_id, target_id)::text
                    FROM legacy_assignments), '{}'), 'UTF8')), 'hex')
            INTO invalid_history, target_counts, historical_count, history_digest;

            IF invalid_history THEN
                RETURN 'unresolved';
            END IF;

            IF EXISTS (SELECT 1 FROM public.audit_logs WHERE "TenantId" = p_tenant_id
                AND "Action" = 'AqResponseCapacityHistoryReconciled'
                AND "MetadataJson" ->> 'historyDigest' IS DISTINCT FROM history_digest) THEN
                RETURN 'unresolved';
            END IF;

            UPDATE public.survey_targets AS target
            SET "AcceptedResponseCount" = target."AcceptedResponseCount"
                    + coalesce((target_counts ->> target."Id"::text)::bigint, 0),
                "ResponseCapacityHistoryReconciled" = true
            WHERE target."TenantId" = p_tenant_id AND target."Id" = ANY(locked_target_ids)
                AND NOT target."ResponseCapacityHistoryReconciled";
            GET DIAGNOSTICS changed_targets = ROW_COUNT;

            UPDATE public.survey_campaigns AS campaign
            SET "AcceptedResponseCount" = campaign."AcceptedResponseCount" + coalesce((
                    SELECT sum((target_counts ->> target."Id"::text)::bigint)::bigint
                    FROM public.survey_targets AS target
                    WHERE target."TenantId" = p_tenant_id AND target."CampaignId" = campaign."Id"), 0),
                "ResponseCapacityHistoryReconciled" = true
            WHERE campaign."TenantId" = p_tenant_id AND campaign."Id" = ANY(locked_campaign_ids)
                AND NOT campaign."ResponseCapacityHistoryReconciled";
            GET DIAGNOSTICS changed_campaigns = ROW_COUNT;

            INSERT INTO public.audit_logs ("Id", "TenantId", "Action", "EntityType", "EntityId", "CreatedAt", "MetadataJson")
            VALUES (gen_random_uuid(), p_tenant_id, 'AqResponseCapacityHistoryReconciled', 'Tenant', p_tenant_id, now(),
                jsonb_build_object('historyReference', p_history_reference, 'historyDigest', history_digest, 'historicalAccepted', historical_count,
                    'targetsReconciled', changed_targets, 'campaignsReconciled', changed_campaigns));
            RETURN 'reconciled';
        END
        $function$;

        """;

    internal const string RevokePublicReconciliation = """
        REVOKE ALL ON FUNCTION public.aq_reconcile_response_capacity(uuid, uuid, jsonb) FROM PUBLIC;
        """;

    internal const string Remove = """
        DROP FUNCTION public.aq_reconcile_response_capacity(uuid, uuid, jsonb);
        DROP TRIGGER aq_submission_preserve_response_capacity_marker ON public.form_submissions;
        DROP TRIGGER aq_submission_consume_response_capacity ON public.form_submissions;
        DROP FUNCTION public.aq_consume_response_capacity();
        """;
}
