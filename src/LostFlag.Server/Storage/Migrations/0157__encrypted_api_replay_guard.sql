CREATE TABLE encrypted_api_requests (
    request_id varchar(32) PRIMARY KEY,
    expires_at timestamptz NOT NULL
);
CREATE INDEX encrypted_api_requests_expiry_idx ON encrypted_api_requests (expires_at);
