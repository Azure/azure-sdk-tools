import type { MentionEntity } from '@microsoft/teams.api';

export type TeamsMentionAccount = Omit<MentionEntity['mentioned'], 'role'> & {
    role?: MentionEntity['mentioned']['role'];
};

export type TeamsMention = {
    text?: string | null;
    mentioned: TeamsMentionAccount;
};

export function getTeamsMentionEntities(
    message: string,
    mentions: TeamsMention[] | null = []
): MentionEntity[] {
    const entities = new Map<string, MentionEntity>();
    for (const mention of mentions ?? []) {
        if (!mention.text || !mention.mentioned.id) {
            throw new Error('Teams mentions require non-empty text and a user ID.');
        }
        if (!message.includes(mention.text)) continue;
        const existing = entities.get(mention.text);
        if (existing && existing.mentioned.id !== mention.mentioned.id) {
            throw new Error('Different Teams users cannot share the same mention text.');
        }
        entities.set(mention.text, {
            ...mention,
            mentioned: mention.mentioned as MentionEntity['mentioned'],
            type: 'mention',
        });
    }
    return [...entities.values()];
}
