import type { Activity } from '@microsoft/teams.api';

export function getTurnContextLogMeta(context: {
  activity: Pick<Activity, 'id' | 'conversation' | 'timestamp' | 'type'>;
}) {
  const { activity } = context;

  return {
    activityId: activity.id,
    convId: activity.conversation.id,
    timestamp: activity.timestamp,
    type: activity.type,
  };
}
