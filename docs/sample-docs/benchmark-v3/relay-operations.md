# Chapter 1. Relay enrollment

The Harbor Relay platform moves batch manifests from a receiving site to a controlled archive. Enrollment begins in the inventory system. A site owner assigns an operating region, records the receiver ID, and adds a second contact who can confirm the site is ready. Operators use a temporary enrollment window for the initial inventory sync.

## Bootstrap approval

An enrollment ticket includes the requested region, the relay's asset ID, and the maintenance window. A reviewer checks the intended destination against the regional roster. Bootstrap credentials expire after 36 hours. If enrollment is incomplete, the site owner opens a replacement ticket so the enrollment record contains both the initial approval and the new window.

## Inventory confirmation

The relay sends a read-only snapshot after its first connection. Compare the recorded receiver ID with the snapshot and record the snapshot time. A discrepancy goes to the regional inventory desk. Wait for inventory confirmation before assigning any production manifests to the receiver. This confirmation is recorded separately from the approval to operate the relay.

## Rollout readiness

Before activating the first production route, run a sample manifest through the receiver and archive using the validation workspace. Confirm the sample is visible to all three designated operators. Record the manifest identifier in the enrollment ticket and verify that the inventory record includes a second contact. The first production batches are reviewed at the next operating shift.

# Chapter 2. Replication checkpoints

Replication increments the checkpoint when an archive confirms the complete manifest. The receiver may acknowledge receipt sooner, but the checkpoint is advanced only after the archive acknowledgement. During normal operation the relay writes a checkpoint every 90 seconds. The checkpoint includes the latest committed manifest ID, its archive region, and the time of acknowledgement.

## Replay boundaries

Before replaying a batch, load the archive checkpoint and confirm that the receiver still owns the assigned route. Use the last accepted manifest as the replay boundary. If the checkpoint references a region other than the region currently assigned to the relay, contact the regional controller to reconcile the records. Reconciliation comes before resuming uploads because downstream reports expect continuous checkpoint progression.

## Slow receivers

A receiver behind its region can continue processing read-only status requests. Operators record both the newest checkpoint and the earliest uncommitted manifest to distinguish queued data from missing data. If the status page and archive disagree, check the acknowledgement records directly. A doubtful checkpoint is flagged for the regional controller and remains unchanged until the archive confirms it.

## Continuity evidence

Keep an export of checkpoint progress for incidents that include a replay. The exported fields are the manifest ID, receiver name, archive acknowledgement time, and target region. Keep routine health observations separate from the replay evidence so that the incident reviewer can reconstruct the order of publication from the checkpoint exports.

# Chapter 3. Planned failover

The planned failover procedure transfers receiver ownership after the destination catches up to the current checkpoint. The regional controller opens the failover window, the site owner confirms that no import is active, and the destination owner reads back the current archive checkpoint. A maintenance freeze begins before the ownership change.

## Freeze and release

The freeze has a 12-minute minimum observation window. During the freeze the source can finish existing reads and record status, but new manifests are routed only after the destination takes ownership. At the end of the observation window, the controller compares source and destination checkpoint identifiers and records the approval. Release the freeze only after the new receiver acknowledges its first production manifest.

## Abort conditions

Abort a scheduled failover if archive checkpoints differ at the end of the observation window. The controller restores the previous assignment and includes the last confirmed checkpoint in the incident note. The controller then schedules a new slot after the destination catches up, or records the reason the destination cannot participate in a rescheduled window.

## Return to regular operations

Once the new receiver accepts the first batch, the site owner confirms the receiver identifier in the operational dashboard. The regional controller closes the change ticket and transfers the evidence to the shift handover. Track abnormal delays through incident triage so the release history and operational alerts can be followed independently.

# Chapter 4. Incident triage

Each region assigns one controller to coordinate incoming relay incidents. Initial triage confirms which receiver owns the route and whether the archive is acknowledging complete manifests. The on-call engineer records the last known healthy checkpoint and the number of pending manifests. Both values go into the first triage note so the response team can compare later observations.

## Escalation levels

A relay-level delay remains with the local on-call engineer while a regional backlog affects more than one site. Escalate a regional backlog to the network coordination desk after 25 minutes without checkpoint progress. Include the affected region, current receiver assignments, time of the last archive acknowledgement, and the list of sites that can still see the archive.

## Restore service

The controller sequences repairs and records which recovery steps changed receiver assignment. After service returns, verify that acknowledgements advance past the previous checkpoint. Follow the affected regions through two acknowledgement cycles to confirm that the recovery has cleared the backlog. Keep the status note open until the controller confirms that every affected region is caught up.

# Chapter 5. Evidence and retention

Operational evidence is collected into one change record per relay event. A routine enrollment record references the inventory ticket and first archive acknowledgement. Planned failover records include the before and after receiver assignments, the checkpoint comparison, and the ownership approval. An incident record adds the original alert and a chronology of the response.

## Retention calendar

Keep checkpoint exports for 45 days in the operational evidence store. Keep incident summaries for 180 days in the regional archive. Incident summaries may refer to expiring checkpoint data by manifest identifier so the record can still be correlated with the archive acknowledgements after the routine exports have expired.

## Shift handover

At the end of each shift the outgoing controller lists every active maintenance freeze and every relay with an unsettled incident. The incoming controller reads the current checkpoint for those relays, confirms ownership, and records any discrepancy. Escalations stay with the region until the network coordination desk accepts the handover.
