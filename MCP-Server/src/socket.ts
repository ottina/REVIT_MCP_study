/**
 * Revit Socket Client
 * Handles WebSocket communication with Revit Plugin
 */

import WebSocket from 'ws';

export interface RevitCommand {
    commandName: string;
    parameters: Record<string, any>;
    requestId?: string;
}

export interface RevitResponse {
    success: boolean;
    data?: any;
    error?: string;
    requestId?: string;
}

// 預設 port 為 8966，可透過環境變數 REVIT_MCP_PORT 覆寫
const DEFAULT_PORT = 8966;

function getConfiguredPort(): number {
    const envPort = process.env.REVIT_MCP_PORT;
    if (envPort) {
        const parsed = parseInt(envPort, 10);
        if (!isNaN(parsed) && parsed >= 1024 && parsed <= 65535) {
            return parsed;
        }
        console.error(`[Socket] Invalid REVIT_MCP_PORT="${envPort}", using default ${DEFAULT_PORT}`);
    }
    return DEFAULT_PORT;
}

export class RevitSocketClient {
    private ws: WebSocket | null = null;
    private host: string = 'localhost';
    private port: number = DEFAULT_PORT;
    private reconnectInterval: number = 5000; // 5 seconds
    private responseHandlers: Map<string, (response: RevitResponse) => void> = new Map();
    private connecting: Promise<void> | null = null;
    private reconnectTimer: NodeJS.Timeout | null = null;
    private stopped: boolean = false;

    /**
     * 連線時回報給 Revit add-in 的客戶端名稱（來自 MCP initialize 的 clientInfo.name，
     * 例如 claude-code / claude-ai / Visual Studio Code）。由 index.ts 在連線前設定。
     * add-in 會以此顯示「目前佔用連線的工具」。
     */
    public clientName: string = "unknown";

    constructor(host: string = 'localhost', port?: number) {
        this.host = host;
        this.port = port ?? getConfiguredPort();
    }

    /**
     * Connect to Revit Plugin
     */
    async connect(): Promise<void> {
        // 已連線 / 連線中：不要再開第二條。
        // 以前每次 connect() 都直接覆寫 this.ws，背景重連和工具呼叫同時連線時，
        // 先連上的那條會變成沒人管的「孤兒連線」並一直佔著 Revit 的獨佔鎖，之後每次都 409。
        if (this.isConnected()) return;
        if (this.connecting) return this.connecting;
        if (this.reconnectTimer) {
            clearTimeout(this.reconnectTimer);
            this.reconnectTimer = null;
        }
        this.stopped = false;

        this.connecting = new Promise<void>((resolve, reject) => {
            const wsUrl = `ws://${this.host}:${this.port}/?client=${encodeURIComponent(this.clientName)}`;
            console.error(`[Socket] Connecting to Revit: ${wsUrl}`);

            const ws = new WebSocket(wsUrl);
            let settled = false;
            const finish = (err?: Error) => {
                if (settled) return;
                settled = true;
                clearTimeout(timer);
                this.connecting = null;
                if (err) reject(err); else resolve();
            };

            const timer = setTimeout(() => {
                if (ws.readyState !== WebSocket.OPEN) {
                    ws.terminate();
                    finish(new Error('Connection Timeout: Please ensure Revit Plugin is running and MCP server is enabled'));
                }
            }, 10000);

            ws.on('open', () => {
                console.error('[Socket] Connected to Revit Plugin');
                this.ws = ws;
                finish();
            });

            ws.on('unexpected-response', (_req, res) => {
                const code = res.statusCode;
                ws.terminate();
                finish(new Error(code === 409
                    ? 'Revit MCP 連線已被其他客戶端佔用 (409)：請關閉其他連線中的 AI 工具，或在 Revit 的 MCP 設定把服務關掉再打開'
                    : `Unexpected server response: ${code}`));
            });

            ws.on('message', (data: WebSocket.Data) => this.handleMessage(data));

            ws.on('error', (error) => {
                console.error('[Socket] WebSocket Error:', error);
                finish(error);
            });

            ws.on('close', () => {
                const wasActive = this.ws === ws;
                finish(new Error('Connection closed before it was established'));
                if (!wasActive) return;          // 失敗的嘗試不影響目前的連線
                console.error('[Socket] Connection closed');
                this.ws = null;
                this.failPendingRequests('Revit 連線中斷');
                if (!this.stopped) this.scheduleReconnect();
            });
        });
        return this.connecting;
    }

    private scheduleReconnect(): void {
        if (this.reconnectTimer) return;
        this.reconnectTimer = setTimeout(() => {
            this.reconnectTimer = null;
            console.error('[Socket] Attempting to reconnect...');
            this.connect().catch(err => {
                console.error('[Socket] Reconnection failed:', err?.message ?? err);
            });
        }, this.reconnectInterval);
    }

    private handleMessage(data: WebSocket.Data): void {
        try {
            const rawResponse = JSON.parse(data.toString());
            // Map PascalCase from C# to camelCase for internal use
            const response: RevitResponse = {
                success: rawResponse.Success,
                data: rawResponse.Data,
                error: rawResponse.Error,
                requestId: rawResponse.RequestId,
            };
            console.error('[Socket] Received response:', response);

            // Handle Response
            if (response.requestId) {
                const handler = this.responseHandlers.get(response.requestId);
                if (handler) {
                    handler(response);
                    this.responseHandlers.delete(response.requestId);
                }
            }
        } catch (error) {
            console.error('[Socket] Failed to parse message:', error);
        }
    }

    private failPendingRequests(reason: string): void {
        for (const handler of this.responseHandlers.values()) {
            handler({ success: false, error: reason });
        }
        this.responseHandlers.clear();
    }

    /**
     * Send command to Revit
     */
    async sendCommand(commandName: string, parameters: Record<string, any> = {}, timeoutMs: number = 30000): Promise<RevitResponse> {
        if (!this.isConnected()) {
            throw new Error('Not connected to Revit Plugin');
        }

        const requestId = this.generateRequestId();
        const command = {
            CommandName: commandName,
            Parameters: parameters,
            RequestId: requestId,
        };

        console.error(`[Socket] Sending command: ${commandName}`, parameters);

        return new Promise((resolve, reject) => {
            // Register response handler
            this.responseHandlers.set(requestId, (response: RevitResponse) => {
                if (response.success) {
                    resolve(response);
                } else {
                    reject(new Error(response.error || 'Command failed'));
                }
            });

            // Send command
            this.ws?.send(JSON.stringify(command));

            // Request Timeout
            setTimeout(() => {
                if (this.responseHandlers.has(requestId)) {
                    this.responseHandlers.delete(requestId);
                    reject(new Error('Command timed out'));
                }
            }, timeoutMs); // default 30 seconds; cross-document commands pass a longer value
        });
    }

    /**
     * Check connection status
     */
    isConnected(): boolean {
        return this.ws !== null && this.ws.readyState === WebSocket.OPEN;
    }

    /**
     * Disconnect
     */
    disconnect(): void {
        this.stopped = true;
        if (this.reconnectTimer) {
            clearTimeout(this.reconnectTimer);
            this.reconnectTimer = null;
        }
        if (this.ws) {
            this.ws.close();
            this.ws = null;
        }
    }

    /**
     * Generate Request ID
     */
    private generateRequestId(): string {
        return `req_${Date.now()}_${Math.random().toString(36).substr(2, 9)}`;
    }
}