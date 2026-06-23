export class GhMailClient {
  constructor(private baseUrl: string, private apiKey: string) {}

  private async request(path: string, init: RequestInit = {}) {
    const res = await fetch(`${this.baseUrl.replace(/\/$/, '')}${path}`, {
      ...init,
      headers: {
        'content-type': 'application/json',
        authorization: `Bearer ${this.apiKey}`,
        ...(init.headers || {})
      }
    });
    if (!res.ok) throw new Error(await res.text());
    return res.json();
  }

  send(message: unknown) { return this.request('/v1/send', { method: 'POST', body: JSON.stringify(message) }); }
  sendBulk(batch: unknown) { return this.request('/v1/send/bulk', { method: 'POST', body: JSON.stringify(batch) }); }
  createCampaign(campaign: unknown) { return this.request('/v1/campaigns', { method: 'POST', body: JSON.stringify(campaign) }); }
  getMessage(id: string) { return this.request(`/v1/messages/${encodeURIComponent(id)}`); }
  getEvents(take = 100) { return this.request(`/v1/events?take=${take}`); }
  getAnalytics() { return this.request('/v1/analytics'); }
}
