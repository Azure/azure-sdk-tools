# Overdue release plan maintenance

These CLI-only commands list overdue release plans, send reminders, and abandon
eligible inactive plans. **Preview with `--dry-run` before running cleanup.**

## Scope and grace period

The scan considers Azure DevOps release plans in `New`, `Not Started`, or
`In Progress` state, excluding plans tagged `Release Planner App Test`.
A plan is overdue when the current UTC month is later than its recorded SDK
target release month. The scan accepts full or abbreviated English month names
(`September 2026` or `Sep 2026`); missing or unparseable target months are excluded.

The first overdue calendar month is for reminders only. Cleanup can begin in
the following month, provided the plan also meets the eligibility rules below:

| Target month   | Reminder-only grace month | Earliest cleanup date |
| -------------- | ------------------------- | --------------------- |
| September 2026 | October 2026              | November 1, 2026      |
| December 2026  | January 2027              | February 1, 2027      |

The grace period is based on the recorded target month, not creation date or
the first reminder. Recent activity is a separate protection described below.
Creation age and SDK generation status are
not additional eligibility checks. Review incorrect dates before cleanup; the
scan does not infer or repair them. A previously delivered warning is not a
prerequisite: an already-eligible plan can be abandoned on its first scan. The
emails do not promise a grace month after receipt.

## Plans without a target month

A plan whose target month is `auto` has no calendar deadline. It is timed from
its Azure DevOps creation date instead. Both thresholds are constants
(`AutoTargetMonthWarningDays` and `AutoTargetMonthAbandonDays` in
`ReleasePlanWorkItem`) and are pending confirmation.

- **Warning, 30 or more days after creation:** if no SDK is recorded as
  `Released` and no linked SDK PR is merged, the plan appears in `list-overdue`
  with a warning, gets a reminder email, and is warned about in `release-plan`
  create and update output. Open, unmerged PRs do not prevent the warning.
- **Abandonment, 60 or more days after creation:** the plan is eligible only if
  no SDK is released, no linked SDK PR is merged, and the recent activity checks
  below pass. The other eligibility rules below still apply, including approved
  open PR protection. Preview counts younger plans under
  `auto_target_month_not_due`.
- A missing creation date prevents abandonment and reports an evaluation error.
- Setting a real target month moves the plan to the month-based rules.

## Eligibility and reminder policy

The following rules apply after the scope and date checks above. Reminders are
attempted while overdue; abandonment also requires the recent-activity checks below.

| Release type and recorded work | Reminder action | Eligible for abandonment |
| --- | --- | --- |
| Public Preview / GA: any SDK marked `Released` | Update the target month or complete remaining SDK releases | No |
| Public Preview / GA: any merged or approved open SDK PR | Update the target month or complete remaining SDK releases | No |
| Public Preview / GA: no released SDKs and no linked SDK PRs | Update the target month, complete the release, or abandon | Yes |
| Public Preview / GA: no released SDKs and all linked SDK PRs closed without merging | Update the target month, complete the release, or abandon | Yes |
| Public Preview / GA: no released SDKs, no merged PRs, and all open SDK PRs unapproved (including drafts or mixed open/closed PRs) | Update the target month, complete reviews, or abandon | Yes |
| Private Preview: spec PR missing or unmerged | Merge the spec PR, update the target month, or abandon | Yes |
| Private Preview: spec PR merged | No incomplete-spec reminder | No |
| Unknown release type or unverifiable PR status/approval | Update the target month or review the dashboard | No |

- SDK release status comes from the release plan. **Any SDK marked `Released`
  protects a Public Preview/GA plan**, even if no PRs are linked or all are closed.
- For Public Preview/GA, linked SDK PR states and approval come from GitHub, not
  cached Azure DevOps fields. An open PR alone is not protection. GitHub's current
  aggregate `reviewDecision` of `APPROVED` protects an open PR; `REVIEW_REQUIRED`
  and `CHANGES_REQUESTED` do not. Historical or dismissed approvals are not used.
  Any merged PR still protects the plan. Closed, unmerged PRs do not protect it.
- A null, missing, or unrecognized review decision, lookup error, or PR that
  changes state during the approval lookup prevents cleanup and reports an
  evaluation error. No approval field or new column is stored in Azure DevOps.
- Private Preview uses the spec PR's merge state, not API approval.
- Both `GA` and the legacy Azure DevOps value `APEX GA` are read as GA. New
  release-type writes continue to use `GA`.

## Recent activity protection

Automatic cleanup also requires inactivity for more than 30 days by default.
Use the positive `--inactivity-days` option to set a different window. An activity
timestamp exactly at the cutoff still protects the plan. Both preview and actual
cleanup use the same checks:

- A recent Azure DevOps release-plan update protects the plan, including each
  write that records an overdue reminder. Monthly reminders can repeatedly
  prevent abandonment when cleanup runs within the inactivity window.
- Recent activity on any linked SDK PR protects the plan, even when approval
  is pending or changes have been requested. Activity includes commit timestamps,
  submitted reviews, and human comments, including inline review comments and edits.
- Routine bot comments, pending reviews, and CI checks do not reset the clock.
- Missing plan timestamps, unreadable PR history, or GitHub's 250-commit listing
  limit prevent abandonment and report an evaluation error.

Reasons identify the plan update or PR activity and its timestamp. The JSON
`eligibility_reasons` map includes these protected plans, keyed by work-item ID.
Preview counts them under `recent_plan_activity` or `recent_sdk_pr_activity`.
Reminders continue, and manual `release-plan abandon` behavior is unchanged.
These are point-in-time checks; they do not lock GitHub PRs against later activity.

## Commands and output

| Command                                                                    | Behavior                                                                                                               |
| -------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------- |
| `azsdk release-plan list-overdue`                                          | Read-only list of all scoped overdue plans, including protected plans and those still in their grace month. No emails. |
| `azsdk release-plan abandon-overdue --dry-run`                             | Read-only preview of eligible plans using the same checks as cleanup. No updates or emails.                            |
| `azsdk release-plan abandon-overdue`                                       | Marks eligible plans `Abandoned` and attempts confirmation emails. **Performs writes.**                                |
| `azsdk release-plan list-overdue --notify-owners true --emailer-uri <uri>` | Sends overdue reminders and records accepted sends without changing plan states. **Performs writes.**                |

Preview and actual cleanup show plan IDs, dashboard links, statuses, target
months, and reasons. Preview preserves the current statuses; actual cleanup
returns only plans successfully marked `Abandoned`. Displayed IDs use the
release-plan ID, falling back to the work-item ID when necessary.

Add `--output json` for structured output. In cleanup responses, `release_plans`
contains the results and `eligibility_reasons` is keyed by each plan's
`WorkItemId`, which can differ from its `ReleasePlanId`. Preview also includes
`dry_run: true`. Both text and JSON retain partial results alongside errors.

Dry-run output also reports scanned, eligible, skipped, and evaluation-error
counts in `preview_summary`, including totals by exclusion reason.
`skipped_plans` is a simple map of release-plan IDs to dashboard links, falling
back to work-item IDs when a release-plan ID is unavailable. It contains no
per-plan titles, target months, or reason details. Counts cover the plans returned
by the overdue query, not plans already excluded by its state, tag, or date filters.
Each skipped plan counts under its **first exclusion reason**; for example, a
plan in its grace month is not checked for additional PR-based exclusions.
Lookup failures and invalid revisions count as evaluation errors, not confirmed
exclusions. Scanned equals eligible plus skipped plus evaluation errors.

A successful empty preview means no scanned plans qualify. It is a point-in-time
assessment, not a reservation: an actual run re-evaluates eligibility, and a plan
can change or its update can fail after the preview.

## Safety and failures

- **Initial scan failure:** failure to retrieve the plans, including an unreadable
  linked Private Preview API-spec work item, stops that command before processing
  plans. Unreadable spec data is not treated as a missing spec PR.
- **GitHub lookup failure:** an invalid, inaccessible, or failed PR lookup skips
  that plan for cleanup, including a failed approval lookup. The reminder command instead attempts a generic overdue
  email asking the owner to update the target month or review the dashboard,
  without asserting an activity state or recommending abandonment.
- **Concurrent updates:** both modes require a valid work-item revision. Actual
  cleanup atomically checks that revision when changing the state. A revision
  conflict skips the plan with an error, without retry or confirmation email.
- **Partial failures:** cleanup lookup or update errors and reminder-send errors produce a
  nonzero exit code while other plans continue. Preview identifies an incomplete
  eligible list; actual cleanup retains only successful state changes. A successfully
  sent fallback reminder logs the assessment problem as a warning instead of a
  command error. Confirmation delivery is best effort,
  as described below.
- **Cancellation:** stops further processing and the wait for a stalled GitHub
  read. It does not trigger a fallback email or undo completed state changes.

## Notifications and pipeline operation

Azure DevOps read permissions are required for listing and preview; actual
cleanup also requires work-item update permissions. GitHub credentials must
allow reads of linked repositories, including private specs. The CLI supports
`GITHUB_TOKEN` or an existing GitHub CLI login.

Reminders require `--notify-owners true`, a valid `--emailer-uri`, and a valid
submitter email address. After the emailer returns HTTP success (acceptance,
not proof of delivery), the CLI records the current UTC time in the release-plan
work item's `Custom.OverdueLastNotifiedDate` field, replacing any existing
value. The save is tied to the work-item revision the run read, so if the work
item changed after that read (for example, an overlapping run already saved a
date), Azure DevOps refuses the save. Skipped, failed, and unconfirmed sends
leave the field untouched.

Before deploying, confirm the Azure DevOps Date/Time field
`Custom.OverdueLastNotifiedDate` on the release-plan work item type. Grant
the automation write access and confirm the dashboard can read the field. If
the emailer accepts a reminder but the timestamp write fails or is refused, the
command reports both facts and does not resend the email; the field may remain
out of date until a later accepted reminder is successfully recorded. Do not
rerun notifications just to repair that timestamp. Each successful write
advances `System.ChangedDate` and counts as activity for cleanup
(see Recent activity protection).

Assessment failures are logged as warnings when fallback delivery succeeds;
send failures are returned as errors.
Logs identify each release-plan and work-item ID, accepted or failed reminders,
skip reasons, abandonment-email outcomes, and cleanup/reminder summary counts,
including timestamp save failures.

Reminder and abandonment subjects are distinct. Both emails use the assessment's
exact reason; missing PRs, closed PRs, unapproved open PRs, merged or approved PRs,
and released SDKs are not conflated. Unrecognized release types and verification
failures receive separate neutral guidance. Private Preview retains spec-only
completion guidance.

Email deadlines are calculated from the target month in UTC; already-eligible
plans say "eligible now" instead of displaying a past action deadline. Confirmation
emails use the successful update date, not the scheduled cleanup date. Agent
examples suggest a future month based on the send date. Both templates preserve
HTML encoding, dashboard ID fallback, documentation and support links.

Confirmation emails use `AZSDKTOOLS_NOTIFICATION_SERVICE_URL` and the shared
notification service, which currently accepts only `@microsoft.com` recipients.
A missing URL or unsupported recipient skips confirmation; delivery failures are
logged and do not roll back abandonment. **A successful cleanup exit code does
not guarantee email delivery.**

The [unreleased-SDK pipeline](https://github.com/Azure/azure-sdk-tools/blob/main/eng/pipelines/report-unreleased-sdks.yml)
is configured to run on `main` on the first day of each month at 00:00 UTC:

- Scheduled runs perform cleanup, then query again to remind the remaining
  overdue plans. Newly abandoned plans are excluded from that second query.
- Manual pipeline runs attempt reminders only; **they are not read-only previews**.
- The cleanup step allows errors so reminders can still be attempted. Earlier
  setup failures or pipeline cancellation prevent subsequent steps from running;
  a later reminder failure can still fail the job.
- Authorize the pipeline's service connections and configure its existing
  emailer secret. The pipeline installs the latest released CLI, not the checked-out
  source, so publish a version containing these commands before enabling the schedule.
- The pipeline uses the shared 1ES template and explicitly passes
  `--inactivity-days 30`. Older CLI versions reject that option before cleanup,
  rather than silently abandoning plans without the activity check. Publish the
  updated CLI before expecting successful scheduled cleanup; reminders can still
  be attempted when the cleanup command fails.
- Azure DevOps UI schedules override YAML schedules. Remove any temporary UI
  schedule override to restore the monthly YAML schedule; this is a separate
  pipeline setting, not a source-code change.

To continue a release after abandonment, create a new release plan with an
updated SDK target release month. The CLI cannot reopen an abandoned plan.
