# Production Incident Runbook

## Severity Levels & SLAs
- **P1 (Critical Outage):** Complete service unavailability or data loss. Initial acknowledgment SLA is 15 minutes; status updates every 30 minutes until resolved.
- **P2 (Degraded Performance):** Core API latency exceeds p95 > 2000ms or partial feature failure. Initial acknowledgment SLA is 1 hour.

## Escalation Path
1. On-call engineer triages logs and PostgreSQL connection pool health.
2. If unmitigated after 20 minutes for a P1 incident, escalate to the Infrastructure Lead and Engineering Manager.
3. Post-mortem blameless review must be published within 48 hours of resolution.
