// remote-bridge/foliaRemote.ts
// LAN remote bridge: exposes a small stable API on window for the PC listener.
// Keep all custom logic in this directory so upstream merges only ever touch the one mount call.

export type FoliaRemoteCommand =
    | 'play'
    | 'pause'
    | 'resume'
    | 'next'
    | 'prev';

export type FoliaRemoteApi = {
    version: 1;
    play: (query: string) => Promise<boolean>;
    pause: () => Promise<boolean>;
    resume: () => Promise<boolean>;
    next: () => Promise<boolean>;
    prev: () => Promise<boolean>;
};

declare global {
    interface Window {
        __foliaRemote?: FoliaRemoteApi;
    }
}

export const installFoliaRemote = (api: FoliaRemoteApi): (() => void) => {
    window.__foliaRemote = api;
    return () => {
        if (window.__foliaRemote === api) {
            delete window.__foliaRemote;
        }
    };
};