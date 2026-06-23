import requests

class GhMailClient:
    def __init__(self, base_url: str, api_key: str):
        self.base_url = base_url.rstrip('/')
        self.headers = {'Authorization': f'Bearer {api_key}', 'Content-Type': 'application/json'}

    def _request(self, method, path, **kwargs):
        response = requests.request(method, self.base_url + path, headers=self.headers, **kwargs)
        response.raise_for_status()
        return response.json()

    def send(self, message):
        return self._request('POST', '/v1/send', json=message)

    def send_bulk(self, batch):
        return self._request('POST', '/v1/send/bulk', json=batch)

    def create_campaign(self, campaign):
        return self._request('POST', '/v1/campaigns', json=campaign)

    def get_message(self, message_id):
        return self._request('GET', f'/v1/messages/{message_id}')
