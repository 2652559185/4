// remote-bridge/useFoliaRemoteBridge.ts
// Connects the LAN remote API to Folia's existing search / playback actions.
// The page polls the PC listener on localhost, so no extra Chrome window or extension is needed.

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

const BRIDGE_ENDPOINT = 'http://127.0.0.1:8765/browser/next';
const POLL_INTERVAL_MS = 400;

export const useFoliaRemoteBridge = (handlers: FoliaRemoteBridgeHandlers): void => {
    const latest = useRef(handlers);
    latest.current = handlers;

    useEffect(() => {
        const runCommand = async (action: string, query?: string): Promise<boolean> => {
            try {
                if (action === 'play') {
                    const q = typeof query === 'string' ? query.trim() : '';
                    if (!q) return false;
                    // Same omni search path as the search page, using the active provider.
                    const page = await omni.searchSongs(q, { limit: 10, offset: 0 });
                    const track = page.items.find((item) => !isSongUnavailable(item)) ?? page.items[0];
                    if (!track) return false;
                    latest.current.playTrack(track);
                    return true;
                }
                if (action === 'pause') {
                    latest.current.pause();
                    return true;
                }
                if (action === 'resume') {
                    await latest.current.resume();
                    return true;
                }
                if (action === 'next') {
                    await latest.current.next();
                    return true;
                }
                if (action === 'prev') {
                    latest.current.prev();
                    return true;
                }
                return false;
            } catch (error) {
                console.warn('[RemoteBridge] command failed:', action, error);
                return false;
            }
        };

        const api = {
            version: 1 as const,
            play: (query: string) => runCommand('play', query),
            pause: () => runCommand('pause'),
            resume: () => runCommand('resume'),
            next: () => runCommand('next'),
            prev: () => runCommand('prev'),
        };
        const cleanupApi = installFoliaRemote(api);

        let lastId = 0;
        let stopped = false;
        let timer = 0;
        const poll = async (): Promise<void> => {
            if (stopped) return;
            try {
                const response = await fetch(`${BRIDGE_ENDPOINT}?since=${lastId}`, {
                    cache: 'no-store',
                    mode: 'cors',
                });
                if (response.ok) {
                    const data = await response.json() as {
                        latestId?: number;
                        command?: { id?: number; action?: string; query?: string } | null;
                    };
                    const latestId = typeof data.latestId === 'number' ? data.latestId : lastId;
                    if (lastId === 0 || latestId < lastId) {
                        // First poll or listener restart: sync id without replaying old commands.
                        lastId = latestId;
                    } else if (data.command && typeof data.command.id === 'number' && data.command.id > lastId) {
                        lastId = data.command.id;
                        await runCommand(data.command.action || '', data.command.query);
                    }
                }
            } catch {
                // PC listener not running or local network permission not granted yet; retry silently.
            }
            if (!stopped) timer = window.setTimeout(() => { void poll(); }, POLL_INTERVAL_MS);
        };
        void poll();

        return () => {
            stopped = true;
            window.clearTimeout(timer);
            cleanupApi();
        };
    }, []);
};