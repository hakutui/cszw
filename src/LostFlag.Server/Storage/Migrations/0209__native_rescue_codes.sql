-- Keep historical request identities/codes intact while exposing native-entry codes.
LOCK TABLE player_rescue_requests IN SHARE ROW EXCLUSIVE MODE;
ALTER TABLE player_rescue_requests ADD COLUMN native_rescue_code TEXT;
ALTER TABLE player_rescue_requests ADD CONSTRAINT player_rescue_requests_native_code_format
    CHECK (native_rescue_code IS NULL OR
        (native_rescue_code ~ '^[23458defhjmnrtABDEFGHJLMNQRT]{9}$' AND
         (rescue_code !~ '^[23458defhjmnrtABDEFGHJLMNQRT]{9}$' OR native_rescue_code=rescue_code)));
CREATE UNIQUE INDEX player_rescue_requests_native_code ON player_rescue_requests(native_rescue_code);

-- Reserve every compatible original first, so an alias cannot shadow a custom code.
UPDATE player_rescue_requests SET native_rescue_code=rescue_code
WHERE rescue_code ~ '^[23458defhjmnrtABDEFGHJLMNQRT]{9}$';

DO $$
DECLARE
    alphabet CONSTANT TEXT := '23458defhjmnrtABDEFGHJLMNQRT';
    request RECORD;
    attempt INTEGER;
    digit INTEGER;
    code_number NUMERIC;
    candidate TEXT;
    allocated BOOLEAN;
BEGIN
    FOR request IN SELECT auth_id FROM player_rescue_requests
        WHERE requester_user_id IS NOT NULL AND native_rescue_code IS NULL ORDER BY auth_id
    LOOP
        allocated := FALSE;
        FOR attempt IN 0..31 LOOP
            code_number := mod(request.auth_id::numeric + attempt * 104729, power(length(alphabet)::numeric,9));
            candidate := '';
            FOR digit IN 1..9 LOOP
                candidate := substr(alphabet,1+mod(code_number,length(alphabet))::integer,1) || candidate;
                code_number := trunc(code_number / length(alphabet));
            END LOOP;
            UPDATE player_rescue_requests SET native_rescue_code=candidate
                WHERE auth_id=request.auth_id AND NOT EXISTS
                    (SELECT 1 FROM player_rescue_requests WHERE native_rescue_code=candidate);
            IF FOUND THEN
                allocated := TRUE;
                EXIT;
            END IF;
        END LOOP;
        IF NOT allocated THEN
            RAISE EXCEPTION 'Cannot allocate native rescue code for request %',request.auth_id;
        END IF;
    END LOOP;
END $$;
