-- Read-only. A missing collection can be intentional. Inspect before taking action.
WITH counts AS (
    SELECT p."PolicyNumber", v."Version", v."EffectiveDate", v."Id",
           (SELECT count(*) FROM "PolicyChunks" c WHERE c."PolicyVersionId" = v."Id") AS chunks,
           (SELECT count(*) FROM "CoverageItems" c WHERE c."PolicyVersionId" = v."Id") AS coverage,
           (SELECT count(*) FROM "Exclusions" e WHERE e."PolicyVersionId" = v."Id") AS exclusions
    FROM "PolicyVersions" v JOIN "Policies" p ON p."Id" = v."PolicyId"
)
SELECT * FROM counts
WHERE chunks = 0 OR coverage = 0
ORDER BY "PolicyNumber", "Version";
