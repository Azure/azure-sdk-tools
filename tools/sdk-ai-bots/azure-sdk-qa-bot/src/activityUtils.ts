import type { ActivityLike, ActivityParams } from '@microsoft/teams.api';
import type { IActivityContext } from '@microsoft/teams.apps';
import { logger } from './logging/logger.js';

/**
 * Send Teams activity with retry
 *
 * @param context The activity context for the current turn.
 * @param activityOrText The activity or text to send.
 * @param maxRetries The max retry times.
 * @returns A promise with the sent activity.
 */
export async function sendActivityWithRetry(
  context: Pick<IActivityContext, 'send'>,
  activityOrText: ActivityLike,
  maxRetries: number = 5
) {
  for (let attempt = 0; attempt <= maxRetries; attempt++) {
    try {
      return await context.send(activityOrText);
    } catch (e: any) {
      const status = e?.statusCode ?? e?.response?.status ?? e?.status;
      if (status !== 429) throw e;

      logger.info("429 exception occurred. retry to send activity.");
      await retryHelper(e, attempt, maxRetries);
    }
  }
}

/**
 * Update Teams activity with retry
 *
 * @param context The activity context for the current turn.
 * @param activity The replacement for the original activity (must include id).
 * @param maxRetries The max retry times.
 * @returns A promise with the updated resource.
 */
export async function updateActivityWithRetry(
  context: Pick<IActivityContext, 'api' | 'activity'>,
  activity: ActivityParams & { id: string },
  maxRetries: number = 5
) {
  for (let attempt = 0; attempt <= maxRetries; attempt++) {
    try {
      return await context.api.conversations.activities(context.activity.conversation.id).update(activity.id, activity);
    } catch (e: any) {
      const status = e?.statusCode ?? e?.response?.status ?? e?.status;
      if (status !== 429) throw e;

      logger.info("429 exception occurred. retry to update activity.");
      await retryHelper(e, attempt, maxRetries);
    }
  }
}

async function retryHelper(e: any, attempt: number, maxRetries: number) {
    if (attempt === maxRetries) {
        logger.warn("Retry attempts have exceeded the configured retry limit.")
        throw e;
      }
    // Retry-After might be in seconds; fall back to exponential if missing
    let retryAfter =
        e?.response?.headers?.["retry-after"] ??
        e?.response?.headers?.["Retry-After"] ??
        (typeof e?.response?.headers?.get === "function" ? e?.response?.headers.get("retry-after") : undefined);
    if (!retryAfter && e?.headers) {
        retryAfter =
        e?.headers?.["retry-after"] ??
        e?.headers?.["Retry-After"];
    }

    const retryAfterMS = retryAfterToMs(retryAfter);
    const baseDelayMs = retryAfterMS
    ? retryAfterMS
    : Math.min(60000, 1000 * Math.pow(2, attempt));

    // add jitter to avoid synchronized retries across instances
    const jitterMs = Math.floor(Math.random() * 250);
    await new Promise((r) => setTimeout(r, baseDelayMs + jitterMs));
}


function retryAfterToMs(value: string | null | undefined): number | undefined {
  if (!value) return undefined;

  // 1) seconds form
  const seconds = Number(value);
  if (Number.isFinite(seconds)) return Math.max(0, seconds) * 1000;

  // 2) HTTP date form
  const dateMs = Date.parse(value);
  if (!Number.isNaN(dateMs)) return Math.max(0, dateMs - Date.now());

  return undefined;
}
