import { Injectable, inject } from '@angular/core';
import { HubConnectionBuilder, HttpTransportType, LogLevel } from '@microsoft/signalr';
import { environment } from '../../../environments/environment';
import { AuthService } from '../auth/auth.service';

export type BoardConnection = 'connecting' | 'live' | 'reconnecting' | 'offline';

@Injectable({ providedIn: 'root' })
export class ProjectBoardLive {
  private readonly auth = inject(AuthService);

  watch(projectId: string, status: (state: BoardConnection) => void, refresh: () => void) {
    const connection = new HubConnectionBuilder()
      .withUrl(`${environment.apiUrl}/hubs/project-board`, {
        accessTokenFactory: () => this.auth.tokenForConnection(),
        transport: HttpTransportType.WebSockets | HttpTransportType.LongPolling,
        withCredentials: false,
      })
      .withAutomaticReconnect([0, 1000, 3000, 10000])
      .configureLogging(LogLevel.None)
      .build();
    let stopped = false;
    let retry: ReturnType<typeof setTimeout> | undefined;

    const schedule = () => {
      if (stopped || retry) return;
      status('offline');
      retry = setTimeout(() => {
        retry = undefined;
        void start();
      }, 5000);
    };
    const stop = () => {
      stopped = true;
      clearTimeout(retry);
      void connection.stop();
    };
    const join = async () => {
      if (stopped) return;
      try {
        const joined = await connection.invoke<boolean>('WatchProject', projectId);
        if (stopped) return;
        if (!joined) {
          status('offline');
          stop();
          return;
        }
        status('live');
        refresh();
      } catch {
        if (!stopped) {
          await connection.stop();
          schedule();
        }
      }
    };
    const start = async () => {
      if (stopped) return;
      status('connecting');
      try {
        await connection.start();
        await join();
      } catch {
        schedule();
      }
    };

    connection.on('BoardChanged', () => { if (!stopped) refresh(); });
    connection.onreconnecting(() => { if (!stopped) status('reconnecting'); });
    connection.onreconnected(() => { void join(); });
    connection.onclose(schedule);
    void start();
    return stop;
  }
}
