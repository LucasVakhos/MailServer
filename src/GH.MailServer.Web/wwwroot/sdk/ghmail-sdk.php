<?php
final class GhMailClient {
    public function __construct(private string $baseUrl, private string $apiKey) {}

    private function request(string $method, string $path, array $payload = null): array {
        $ch = curl_init(rtrim($this->baseUrl, '/') . $path);
        curl_setopt($ch, CURLOPT_CUSTOMREQUEST, $method);
        curl_setopt($ch, CURLOPT_RETURNTRANSFER, true);
        curl_setopt($ch, CURLOPT_HTTPHEADER, [
            'Authorization: Bearer ' . $this->apiKey,
            'Content-Type: application/json'
        ]);
        if ($payload !== null) curl_setopt($ch, CURLOPT_POSTFIELDS, json_encode($payload));
        $body = curl_exec($ch);
        $code = curl_getinfo($ch, CURLINFO_RESPONSE_CODE);
        curl_close($ch);
        if ($code < 200 || $code >= 300) throw new RuntimeException($body ?: 'GH.Mail API error');
        return json_decode($body, true) ?: [];
    }

    public function send(array $message): array { return $this->request('POST', '/v1/send', $message); }
    public function sendBulk(array $batch): array { return $this->request('POST', '/v1/send/bulk', $batch); }
    public function createCampaign(array $campaign): array { return $this->request('POST', '/v1/campaigns', $campaign); }
    public function getMessage(string $id): array { return $this->request('GET', '/v1/messages/' . rawurlencode($id)); }
}
