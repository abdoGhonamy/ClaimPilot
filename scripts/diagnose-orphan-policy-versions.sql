-- Read-only diagnostic for orphaned or incomplete policy versions in ClaimPilot.
-- Lists suspect versions with policy metadata, effective date, and independent
-- chunk, embedding, coverage, and exclusion counts (no Cartesian join inflation).
-- Strictly read-only: NEVER modifies or deletes data.
--
-- Usage:
--   psql "$CONNECTION_STRING" -f scripts/diagnose-orphan-policy-versions.sql

WITH chunk_counts AS (
    SELECT
        "PolicyVersionId",
        COUNT(*)::bigint AS chunk_count
    FROM "PolicyChunks"
    GROUP BY "PolicyVersionId"
),
embedding_counts AS (
    SELECT
        c."PolicyVersionId",
        COUNT(e."Id")::bigint AS embedding_count
    FROM "PolicyChunks" c
    INNER JOIN "PolicyChunkEmbeddings" e ON e."PolicyChunkId" = c."Id"
    GROUP BY c."PolicyVersionId"
),
coverage_counts AS (
    SELECT
        "PolicyVersionId",
        COUNT(*)::bigint AS coverage_count,
        COUNT(*) FILTER (WHERE "IsActive")::bigint AS active_coverage_count
    FROM "CoverageItems"
    GROUP BY "PolicyVersionId"
),
exclusion_counts AS (
    SELECT
        "PolicyVersionId",
        COUNT(*)::bigint AS exclusion_count,
        COUNT(*) FILTER (WHERE "IsActive")::bigint AS active_exclusion_count
    FROM "Exclusions"
    GROUP BY "PolicyVersionId"
)
SELECT
    p."PolicyNumber" AS policy_number,
    p."ProductLine" AS product_line,
    p."Name" AS policy_name,
    pv."Id" AS policy_version_id,
    pv."Version" AS version,
    pv."EffectiveDate" AS effective_date,
    pv."Status" AS version_status,
    COALESCE(ch.chunk_count, 0) AS chunk_count,
    COALESCE(em.embedding_count, 0) AS embedding_count,
    COALESCE(cov.coverage_count, 0) AS coverage_count,
    COALESCE(cov.active_coverage_count, 0) AS active_coverage_count,
    COALESCE(exc.exclusion_count, 0) AS exclusion_count,
    COALESCE(exc.active_exclusion_count, 0) AS active_exclusion_count,
    CASE
        WHEN COALESCE(ch.chunk_count, 0) = 0 AND COALESCE(cov.active_coverage_count, 0) = 0
            THEN 'orphaned_empty_version'
        WHEN COALESCE(ch.chunk_count, 0) = 0
            THEN 'missing_chunks'
        WHEN COALESCE(em.embedding_count, 0) = 0
            THEN 'missing_embeddings'
        WHEN COALESCE(cov.active_coverage_count, 0) = 0
            THEN 'missing_structured_coverage'
        ELSE 'ok'
    END AS diagnostic_status
FROM "PolicyVersions" pv
INNER JOIN "Policies" p ON p."Id" = pv."PolicyId"
LEFT JOIN chunk_counts ch ON ch."PolicyVersionId" = pv."Id"
LEFT JOIN embedding_counts em ON em."PolicyVersionId" = pv."Id"
LEFT JOIN coverage_counts cov ON cov."PolicyVersionId" = pv."Id"
LEFT JOIN exclusion_counts exc ON exc."PolicyVersionId" = pv."Id"
WHERE COALESCE(ch.chunk_count, 0) = 0
   OR COALESCE(em.embedding_count, 0) = 0
   OR COALESCE(cov.active_coverage_count, 0) = 0
ORDER BY p."PolicyNumber", pv."Version";
