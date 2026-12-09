import { appState } from './state.js';

export const WEB_ENROLLMENT_RETRY_POLICY = {
    maxAttempts: 4,
    baseDelayMs: 200,
    maxDelayMs: 2500,
    attemptTimeoutMs: 3500,
    totalBudgetMs: 8000
};

export function getWebAuthHeaders(customRequestId = null, tokenOverride = undefined) {
    const token = tokenOverride !== undefined ? tokenOverride : appState.webAccessToken;
    const traceparent = document.getElementById('traceparentInput')?.value?.trim();
    const reqId = customRequestId || `web-req-${Date.now()}-${Math.floor(Math.random() * 10000)}`;
    const headers = {
        'Content-Type': 'application/json',
        'X-Request-ID': reqId
    };
    if (token) {
        headers['Authorization'] = `Bearer ${token}`;
    }
    if (traceparent) {
        headers['traceparent'] = traceparent;
    }
    return headers;
}

export function getDpcAuthHeaders(customRequestId = null) {
    const token = document.getElementById('authToken').value.trim();
    const traceparent = document.getElementById('traceparentInput')?.value?.trim();
    const reqId = customRequestId || `dpc-req-${Date.now()}-${Math.floor(Math.random() * 10000)}`;
    const headers = {
        'Content-Type': 'application/json',
        'Authorization': `Bearer ${token}`,
        'X-Request-ID': reqId
    };
    if (traceparent) {
        headers['traceparent'] = traceparent;
    }
    return headers;
}

export function generateWebIdempotencyKey() {
    const rand = (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function')
        ? crypto.randomUUID()
        : `${Math.random().toString(36).slice(2)}-${Date.now()}`;
    return `idem-web-${Date.now()}-${rand}`;
}

export function parseRetryAfterMs(retryAfterHeader, nowMs = Date.now()) {
    if (!retryAfterHeader) return 0;
    const trimmed = String(retryAfterHeader).trim();
    if (!trimmed) return 0;
    const seconds = Number(trimmed);
    if (Number.isFinite(seconds) && seconds >= 0) {
        return Math.ceil(seconds * 1000);
    }
    const parsedDateMs = Date.parse(trimmed);
    if (!Number.isNaN(parsedDateMs)) {
        return Math.max(0, parsedDateMs - nowMs);
    }
    return 0;
}

export function parseRetryAfterSeconds(headerValue, fallbackSeconds = 1) {
    if (!headerValue) return fallbackSeconds;
    const parsed = parseFloat(headerValue);
    if (!isNaN(parsed) && parsed >= 0) {
        return Math.min(10, Math.max(0.5, parsed));
    }
    return fallbackSeconds;
}

export function computeWebRetryDelayMs(attemptNumber, retryAfterHeader = null, policy = WEB_ENROLLMENT_RETRY_POLICY) {
    const expDelay = Math.min(policy.maxDelayMs, policy.baseDelayMs * Math.pow(2, Math.max(0, attemptNumber - 1)));
    const jitter = Math.floor(Math.random() * policy.baseDelayMs);
    const computedBackoffWithJitter = expDelay + jitter;
    const retryAfterMs = parseRetryAfterMs(retryAfterHeader);
    return Math.max(computedBackoffWithJitter, retryAfterMs);
}

export function isRetryableWebEnrollmentResponse(status, errorBody) {
    if (status === 429 || status === 503 || status === 502 || status === 504) {
        return true;
    }
    if (status === 409) {
        const errorCode = errorBody && typeof errorBody.error_code === 'string'
            ? errorBody.error_code
            : '';
        return errorCode === 'idempotency_key_in_progress' || errorCode === 'concurrency_conflict';
    }
    return false;
}

export function sleepMs(ms) {
    return new Promise(resolve => setTimeout(resolve, ms));
}

export async function fetchWithIdempotentRetry(url, fetchOptions, maxRetries = 2) {
    let lastError = null;
    for (let attempt = 1; attempt <= maxRetries + 1; attempt++) {
        try {
            const res = await fetch(url, fetchOptions);
            if ((res.status === 429 || res.status === 502 || res.status === 503 || res.status === 504) && attempt <= maxRetries) {
                const delayMs = computeWebRetryDelayMs(attempt, res.headers.get('Retry-After'));
                await sleepMs(delayMs);
                continue;
            }
            return res;
        } catch (err) {
            lastError = err;
            if (attempt <= maxRetries) {
                const delayMs = computeWebRetryDelayMs(attempt, null);
                await sleepMs(delayMs);
                continue;
            }
        }
    }
    throw lastError || new Error('Network error during idempotent request');
}
