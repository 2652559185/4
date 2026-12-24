// remote-bridge/useFoliaRemoteBridge.ts
// Connects the LAN remote API to Folia's existing search / playback actions.
// No UI changes: when this hook is not mounted (desktop/electron) nothing is exposed.

import { useEffect, useRef } from 'react';
import { omni } from '../services/onlineMusic/omni';
import { isSongUnavailable } from '../services/onlineMusic/songAvailability';
import type { UnifiedSong } from '../types';
import { installFoliaRemote } from './foliaRemote';

export type FoliaRemoteBridgeHandlers = {
    playTrack: (track: UnifiedSong) => void;
    pause: () => void;
    resume: () => Promise<void>;
    next: () => Promise<void>;
    prev: () => void;
};

export const useFoliaRemoteBridge = (handlers: FoliaRemoteBridgeHandlers): void => {
    const latest = useRef(handlers);
    latest.current = handlers;

    useEffect(() => {
        const api = {
            version: 1 as const,
            play: async (query: string): Promise<boolean> => {
                const q = typeof query === 'string' ? query.trim() : '';
                if (!q) return false;
                try {
                    // Same omni search path as the search page, using the active provider.
                    const page = await omni.searchSongs(q, { limit: 10, offset: 0 });
                    const track = page.items.find((item) => !isSongUnavailable(item)) ?? page.items[0];
                    if (!track) return false;
                    latest.current.playTrack(track);
                    return true;
                } catch (error) {
                    console.warn('[RemoteBridge] play failed:', error);
                    return false;
                }
            },
            pause: async (): Promise<boolean> => {
                try {
                    latest.current.pause();
                    return true;
                } catch (error) {
                    console.warn('[RemoteBridge] pause failed:', error);
                    return false;
                }
            },
            resume: async (): Promise<boolean> => {
                try {
                    await latest.current.resume();
                    return true;
                } catch (error) {
                    console.warn('[RemoteBridge] resume failed:', error);
                    return false;
                }
            },
            next: async (): Promise<boolean> => {
                try {
                    await latest.current.next();
                    return true;
                } catch (error) {
                    console.warn('[RemoteBridge] next failed:', error);
                    return false;
                }
            },
            prev: async (): Promise<boolean> => {
                try {
                    latest.current.prev();
                    return true;
                } catch (error) {
                    console.warn('[RemoteBridge] prev failed:', error);
                    return false;
                }
            },
        };
        return installFoliaRemote(api);
    }, []);
};