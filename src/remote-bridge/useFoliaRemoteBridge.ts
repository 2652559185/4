// remote-bridge/useFoliaRemoteBridge.ts
// Connects the LAN remote API to Folia's existing search / playback actions.
// Primary path: the PC listener pushes commands over a localhost WebSocket.
// Fallback path: the page polls the same listener over HTTP while the socket is down.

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

const WS_ENDPOINT = 'ws://127.0.0.1:8765/ws';
const HTTP_ENDPOINT = 'http://127.0.0.1:8765/browser/next';
const POLL_INTERVAL_MS = 800;
const RECONNECT_DELAY_MS = 1500;

type IncomingMessage = {
    type?: string;
    latestId?: number;
    id?: number;
    action?: string;
    query?: string;
    command?: { id?: number; action?: string; query?: string } | null;
};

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

        let lastId = -1;
        let stopped = false;
        let socket: WebSocket | null = null;
        let socketOpen = false;
        let reconnectTimer = 0;
        let pollTimer = 0;

        const handleMessage = async (data: IncomingMessage): Promise<void> => {
            if (!data || typeof data !== 'object') return;
            if (typeof data.latestId === 'number' && (lastId < 0 || data.latestId < lastId)) {
                // First sync or listener restart: align id without replaying old commands.
                lastId = data.latestId;
                return;
            }
            const command = data.command || data;
            if (command && typeof command.id === 'number' && command.id > lastId) {
                lastId = command.id;
                await runCommand(command.action || '', command.query);
            }
        };

        const pollOnce = async (): Promise<void> => {
            try {
                const response = await fetch(`${HTTP_ENDPOINT}?since=${lastId}`, {
                    cache: 'no-store',
                    mode: 'cors',
                });
                if (response.ok) {
                    const data = await response.json() as IncomingMessage;
                    await handleMessage(data);
                }
            } catch {
                // Listener not running or local network permission not granted yet.
            }
        };

        const startPolling = (): void => {
            if (pollTimer || stopped) return;
            const loop = async (): Promise<void> => {
                if (stopped) return;
                if (socketOpen) {
                    pollTimer = 0;
                    return;
                }
                await pollOnce();
                if (!stopped && !socketOpen) {
                    pollTimer = window.setTimeout(() => { void loop(); }, POLL_INTERVAL_MS);
                } else {
                    pollTimer = 0;
                }
            };
            void loop();
        };

        const connect = (): void => {
            if (stopped) return;
            try {
                const ws = new WebSocket(WS_ENDPOINT);
                socket = ws;
                ws.onopen = () => {
                    if (socket !== ws) return;
                    socketOpen = true;
                    if (pollTimer) {
                        window.clearTimeout(pollTimer);
                        pollTimer = 0;
                    }
                    // Pick up a command that arrived between the last poll and this connection.
                    void pollOnce();
                };
                ws.onmessage = (event) => {
                    if (socket !== ws) return;
                    try {
                        const parsed = JSON.parse(String(event.data)) as IncomingMessage;
                        void handleMessage(parsed);
                    } catch {
                        // Ignore malformed message.
                    }
                };
                ws.onclose = () => {
                    if (socket !== ws) return;
                    socketOpen = false;
                    socket = null;
                    if (stopped) return;
                    startPolling();
                    reconnectTimer = window.setTimeout(connect, RECONNECT_DELAY_MS);
                };
                ws.onerror = () => {
                    try { ws.close(); } catch { /* ignore */ }
                };
            } catch {
                startPolling();
                reconnectTimer = window.setTimeout(connect, RECONNECT_DELAY_MS);
            }
        };

        connect();
        startPolling();

        return () => {
            stopped = true;
            window.clearTimeout(reconnectTimer);
            window.clearTimeout(pollTimer);
            if (socket) {
                try { socket.close(); } catch { /* ignore */ }
                socket = null;
            }
            cleanupApi();
        };
    }, []);
};