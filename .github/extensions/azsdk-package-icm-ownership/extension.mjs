import { CanvasError, createCanvas, joinSession } from "@microsoft/copilot-sdk/extension";
import manifest from "./extension.json" with { type: "json" };
import { createAdoRequest } from "./ado.mjs";
import { createOwnershipService, OwnershipError, readLookup } from "./ownership.mjs";
import { startServer } from "./server.mjs";

const servers = new Map();
const service = createOwnershipService(createAdoRequest());
const [declaration] = manifest.canvases;
const actionHandlers = {
    lookup: async ({ input }) => {
        try {
            return await service.lookup(input);
        } catch (error) {
            if (error instanceof OwnershipError) throw new CanvasError(error.code, error.message);
            throw new CanvasError("lookup_failed", "The lookup failed unexpectedly. Search again.");
        }
    },
};

await joinSession({
    canvases: { definitions: [createCanvas({
        ...declaration,
        actions: declaration.actions.map((action) => ({ ...action, handler: actionHandlers[action.name] })),
        open: async ({ instanceId, input }) => {
            let entry = servers.get(instanceId);
            if (!entry) {
                let initial;
                try {
                    if (input?.language !== undefined) initial = readLookup(input);
                } catch (error) {
                    if (error instanceof OwnershipError) throw new CanvasError(error.code, error.message);
                    throw error;
                }
                entry = startServer(service, initial);
                servers.set(instanceId, entry);
            }
            try {
                return { title: declaration.displayName, url: (await entry).url };
            } catch (error) {
                if (servers.get(instanceId) === entry) servers.delete(instanceId);
                throw error;
            }
        },
        onClose: async ({ instanceId }) => {
            const entry = servers.get(instanceId);
            if (entry) {
                servers.delete(instanceId);
                const { server } = await entry;
                await new Promise((resolve) => server.close(resolve));
            }
        },
    })] },
});
