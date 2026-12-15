import type { Activity } from '@microsoft/teams.api';

export function getTurnContextLogMeta(context: {
  activity: Pick<Activity, 'id' | 'conversation' | 'from' | 'timestamp' | 'type'>;
}) {
  const { activity } = context;

  return {
    activityId: activity.id,
    convId: activity.conversation.id,
    userId: activity.from.id,
    timestamp: activity.timestamp,
    type: activity.type,
  };
}
