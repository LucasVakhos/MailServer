# Phase 19 — Object Storage / S3 Backend

Added an object-storage layer for attachments, message bodies and archive blobs.

## Services

- `ObjectStorageService`
- `IObjectStorageProvider`
- `LocalDiskStorageProvider`
- `S3StorageProvider` stub
- `MinioStorageProvider` stub

## Features

- Hot / Warm / Cold / Frozen storage tiers
- SHA256 deduplication
- GZip and Brotli compression
- demo AES-ready encryption pipeline placeholder
- restore jobs
- lifecycle policy simulation
- storage provider registry

## API

- `GET /api/storage/stats`
- `GET /api/storage/providers`
- `GET /api/storage/objects`
- `GET /api/storage/object/{id}`
- `POST /api/storage/object`
- `POST /api/storage/tier/{id}`
- `POST /api/storage/restore/{id}`
- `GET /api/storage/jobs`
- `GET /api/storage/policies`
- `POST /api/storage/lifecycle/run`

## UI

- `/storage-vault`
- `/storage-tiers`
- `/storage-jobs`

## Version

`1.0.2.3570`
