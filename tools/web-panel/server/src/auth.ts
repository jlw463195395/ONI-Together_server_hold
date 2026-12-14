import crypto from 'node:crypto';
import type { IncomingMessage } from 'node:http';
import type { NextFunction, Request, Response } from 'express';
import type { PanelConfig } from './types.js';
import { verifyPassword } from './config.js';

export const SESSION_COOKIE_NAME = 'oni_panel_session';

interface SessionPayload {
  sid: string;
  v: number;
  iat: number;
  exp: number;
}

interface LoginAttemptRecord {
  failures: number[];
  lockedUntil: number;
}

export class AuthService {
  private readonly getConfig: () => PanelConfig;
  private readonly revokedSids = new Map<string, number>();
  private readonly loginAttempts = new Map<string, LoginAttemptRecord>();
  private readonly maxFailures: number;
  private readonly windowMs: number;
  private readonly lockoutMs: number;
  private readonly trustProxy: boolean;

  constructor(
    getConfig: () => PanelConfig,
    opts?: { maxFailures?: number; windowMs?: number; lockoutMs?: number; trustProxy?: boolean },
  ) {
    this.getConfig = getConfig;
    this.maxFailures = opts?.maxFailures ?? 5;
    this.windowMs = opts?.windowMs ?? 15 * 60 * 1000;
    this.lockoutMs = opts?.lockoutMs ?? 5 * 60 * 1000;
    this.trustProxy =
      opts?.trustProxy ??
      (process.env.TRUST_PROXY === '1' || process.env.TRUST_PROXY?.toLowerCase() === 'true');
  }

  public getClientIp(req: IncomingMessage | Request): string {
    if (this.trustProxy) {
      const forwarded = req.headers['x-forwarded-for'];
      if (typeof forwarded === 'string' && forwarded.trim()) {
        return forwarded.split(',')[0].trim();
      }
    }
    return req.socket?.remoteAddress || 'unknown';
  }

  public parseCookies(cookieHeader?: string): Record<string, string> {
    const out: Record<string, string> = {};
    if (!cookieHeader) return out;
    const parts = cookieHeader.split(';');
    for (const part of parts) {
      const idx = part.indexOf('=');
      if (idx <= 0) continue;
      const key = part.slice(0, idx).trim();
      const val = part.slice(idx + 1).trim();
      if (key) {
        try {
          out[key] = decodeURIComponent(val);
        } catch {
          out[key] = val;
        }
      }
    }
    return out;
  }

  public signSession(): { token: string; payload: SessionPayload } {
    const cfg = this.getConfig();
    const now = Date.now();
    const ttlMs = Math.max(1, cfg.sessionTtlHours) * 3600 * 1000;
    const payload: SessionPayload = {
      sid: crypto.randomBytes(16).toString('hex'),
      v: cfg.passwordVersion,
      iat: now,
      exp: now + ttlMs,
    };
    const encoded = Buffer.from(JSON.stringify(payload), 'utf8').toString('base64url');
    const sig = this.hmac(encoded, cfg.sessionSecret);
    return { token: `${encoded}.${sig}`, payload };
  }

  public verifyToken(token?: string): SessionPayload | null {
    if (!token || typeof token !== 'string') return null;
    const dot = token.indexOf('.');
    if (dot <= 0 || dot === token.length - 1) return null;
    const encoded = token.slice(0, dot);
    const providedSig = token.slice(dot + 1);
    const cfg = this.getConfig();
    const expectedSig = this.hmac(encoded, cfg.sessionSecret);

    const a = Buffer.from(providedSig, 'utf8');
    const b = Buffer.from(expectedSig, 'utf8');
    if (a.length !== b.length || !crypto.timingSafeEqual(a, b)) {
      return null;
    }

    try {
      const payload = JSON.parse(Buffer.from(encoded, 'base64url').toString('utf8')) as SessionPayload;
      if (!payload || typeof payload.sid !== 'string' || typeof payload.exp !== 'number') {
        return null;
      }
      if (payload.v !== cfg.passwordVersion) {
        return null;
      }
      if (Date.now() >= payload.exp) {
        return null;
      }
      if (this.revokedSids.has(payload.sid)) {
        return null;
      }
      return payload;
    } catch {
      return null;
    }
  }

  public verifyRequest(req: IncomingMessage | Request): SessionPayload | null {
    const cookies = this.parseCookies(req.headers.cookie);
    return this.verifyToken(cookies[SESSION_COOKIE_NAME]);
  }

  public setSessionCookie(req: Request, res: Response, token: string): void {
    const cfg = this.getConfig();
    const maxAgeSec = Math.max(3600, Math.round(cfg.sessionTtlHours * 3600));
    const isHttps =
      req.secure ||
      (this.trustProxy && String(req.headers['x-forwarded-proto'] || '').toLowerCase() === 'https');
    const parts = [
      `${SESSION_COOKIE_NAME}=${encodeURIComponent(token)}`,
      'HttpOnly',
      'SameSite=Lax',
      'Path=/',
      `Max-Age=${maxAgeSec}`,
    ];
    if (isHttps) parts.push('Secure');
    res.setHeader('Set-Cookie', parts.join('; '));
  }

  public clearSessionCookie(res: Response): void {
    res.setHeader(
      'Set-Cookie',
      `${SESSION_COOKIE_NAME}=; HttpOnly; SameSite=Lax; Path=/; Max-Age=0`,
    );
  }

  public revokeFromRequest(req: Request): void {
    const payload = this.verifyRequest(req);
    if (payload) {
      this.revokedSids.set(payload.sid, payload.exp);
      this.pruneRevoked();
    }
  }

  public attemptLogin(
    ip: string,
    password: string,
  ): { ok: true; token: string } | { ok: false; status: number; error: string; retryAfterSec?: number } {
    const now = Date.now();
    this.pruneLoginAttempts(now);
    const rec = this.loginAttempts.get(ip) || { failures: [], lockedUntil: 0 };

    if (rec.lockedUntil > now) {
      const retryAfterSec = Math.max(1, Math.ceil((rec.lockedUntil - now) / 1000));
      return {
        ok: false,
        status: 429,
        error: `登录失败次数过多，请 ${retryAfterSec} 秒后再试`,
        retryAfterSec,
      };
    }

    const cfg = this.getConfig();
    if (!verifyPassword(password, cfg.passwordSalt, cfg.passwordHash)) {
      rec.failures = rec.failures.filter((t) => now - t < this.windowMs);
      rec.failures.push(now);
      if (rec.failures.length >= this.maxFailures) {
        rec.lockedUntil = now + this.lockoutMs;
        rec.failures = [];
      }
      this.loginAttempts.set(ip, rec);
      if (rec.lockedUntil > now) {
        const retryAfterSec = Math.ceil(this.lockoutMs / 1000);
        return {
          ok: false,
          status: 429,
          error: `连续密码错误已触发保护锁定，请 ${retryAfterSec} 秒后再试`,
          retryAfterSec,
        };
      }
      const remaining = Math.max(0, this.maxFailures - rec.failures.length);
      return {
        ok: false,
        status: 401,
        error: `管理员密码错误（剩余 ${remaining} 次尝试机会）`,
      };
    }

    this.loginAttempts.delete(ip);
    const { token } = this.signSession();
    return { ok: true, token };
  }

  public requireAuthMiddleware = (req: Request, res: Response, next: NextFunction): void => {
    const session = this.verifyRequest(req);
    if (!session) {
      res.status(401).json({ error: '未登录或会话已过期，请先登录管理员账号' });
      return;
    }
    next();
  };

  private hmac(data: string, secret: string): string {
    return crypto.createHmac('sha256', secret).update(data).digest('base64url');
  }

  private pruneRevoked(): void {
    const now = Date.now();
    for (const [sid, exp] of this.revokedSids.entries()) {
      if (exp <= now) this.revokedSids.delete(sid);
    }
  }

  private pruneLoginAttempts(now: number): void {
    if (this.loginAttempts.size > 500) {
      for (const [ip, rec] of this.loginAttempts.entries()) {
        if (rec.lockedUntil <= now && rec.failures.every((t) => now - t >= this.windowMs)) {
          this.loginAttempts.delete(ip);
        }
      }
    }
  }
}
