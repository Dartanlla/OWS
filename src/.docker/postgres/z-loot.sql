\connect openworldserver
\set ON_ERROR_STOP on

-- Apply after z-inventory.sql. Safe to repeat.
BEGIN;
CREATE SCHEMA IF NOT EXISTS ows_loot;

-- Every published version of a probability table. The highest version is the current one.
CREATE TABLE IF NOT EXISTS ows_loot.tables (
    customer_guid uuid NOT NULL REFERENCES public.customers (customerguid) ON DELETE CASCADE,
    table_id text NOT NULL CHECK (table_id ~ '^[A-Za-z0-9_.-]{1,80}$'),
    version integer NOT NULL CHECK (version > 0),
    document jsonb NOT NULL CHECK (jsonb_typeof(document) = 'object'),
    published_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (customer_guid, table_id, version)
);

CREATE TABLE IF NOT EXISTS ows_loot.item_categories (
    customer_guid uuid NOT NULL,
    definition_id text NOT NULL,
    category text NOT NULL CHECK (category ~ '^[a-z0-9_.-]{1,40}$'),
    PRIMARY KEY (customer_guid, definition_id),
    FOREIGN KEY (customer_guid, definition_id) REFERENCES ows_inventory.definitions ON DELETE CASCADE
);

-- One playthrough of the dungeons behind one game server. A server's next run ends its previous one.
CREATE TABLE IF NOT EXISTS ows_loot.runs (
    customer_guid uuid NOT NULL REFERENCES public.customers (customerguid) ON DELETE CASCADE,
    run_id uuid NOT NULL,
    server text NOT NULL CHECK (char_length(server) BETWEEN 1 AND 160),
    inside integer[] NOT NULL DEFAULT '{}',
    started_at timestamptz NOT NULL DEFAULT now(),
    reported_at timestamptz NOT NULL DEFAULT now(),
    ended_at timestamptz,
    recovered_at timestamptz,
    PRIMARY KEY (customer_guid, run_id),
    CHECK (recovered_at IS NULL OR ended_at IS NOT NULL)
);
CREATE UNIQUE INDEX IF NOT EXISTS loot_one_run_per_server ON ows_loot.runs (customer_guid, server) WHERE ended_at IS NULL;
CREATE INDEX IF NOT EXISTS loot_ended_runs ON ows_loot.runs (ended_at) WHERE ended_at IS NOT NULL;

CREATE TABLE IF NOT EXISTS ows_loot.containers (
    container_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    customer_guid uuid NOT NULL,
    run_id uuid NOT NULL,
    container_key text NOT NULL CHECK (container_key ~ '^[A-Za-z0-9_.-]{1,120}$'),
    table_id text NOT NULL,
    table_versions jsonb,
    rolled_at timestamptz,
    expired_at timestamptz,
    UNIQUE (customer_guid, run_id, container_key),
    FOREIGN KEY (customer_guid, run_id) REFERENCES ows_loot.runs ON DELETE CASCADE
);

-- quantity is what the container holds. While a session is open it is what the session began with.
CREATE TABLE IF NOT EXISTS ows_loot.container_items (
    item_id uuid PRIMARY KEY,
    container_id bigint NOT NULL REFERENCES ows_loot.containers ON DELETE CASCADE,
    position integer NOT NULL,
    definition_id text NOT NULL,
    quantity integer NOT NULL CHECK (quantity >= 0),
    condition integer CHECK (condition BETWEEN 0 AND 100),
    reserved_for integer,
    reserved_party uuid,
    reserved_at timestamptz,
    shown_to integer,
    UNIQUE (container_id, position),
    CHECK ((reserved_for IS NULL) = (reserved_party IS NULL) AND (reserved_for IS NULL) = (reserved_at IS NULL))
);
CREATE INDEX IF NOT EXISTS loot_reservations ON ows_loot.container_items (reserved_for) WHERE reserved_for IS NOT NULL;

CREATE TABLE IF NOT EXISTS ows_loot.sessions (
    session_id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    customer_guid uuid NOT NULL,
    character_id integer NOT NULL,
    container_id bigint NOT NULL REFERENCES ows_loot.containers ON DELETE CASCADE,
    open_id uuid NOT NULL,
    state text NOT NULL DEFAULT 'open' CHECK (state IN ('open', 'held', 'closed')),
    opened_at timestamptz NOT NULL DEFAULT now(),
    changed_at timestamptz NOT NULL DEFAULT now(),
    UNIQUE (customer_guid, open_id),
    FOREIGN KEY (customer_guid, character_id) REFERENCES public.characters (customerguid, characterid) ON DELETE CASCADE
);
CREATE UNIQUE INDEX IF NOT EXISTS loot_one_session_per_container ON ows_loot.sessions (container_id) WHERE state = 'open';
CREATE UNIQUE INDEX IF NOT EXISTS loot_one_session_per_character ON ows_loot.sessions (customer_guid, character_id) WHERE state = 'open';
CREATE INDEX IF NOT EXISTS loot_held_sessions ON ows_loot.sessions (customer_guid, character_id) WHERE state = 'held';
CREATE INDEX IF NOT EXISTS loot_container_sessions ON ows_loot.sessions (container_id);

-- Every item a session shows, under a reward ID of its own in the inventory's hidden container.
-- settled: the item is in a bag or back in its container.
CREATE TABLE IF NOT EXISTS ows_loot.session_items (
    session_id uuid NOT NULL REFERENCES ows_loot.sessions ON DELETE CASCADE,
    item_id uuid NOT NULL REFERENCES ows_loot.container_items ON DELETE CASCADE,
    reward_id uuid NOT NULL UNIQUE,
    quantity integer NOT NULL CHECK (quantity > 0),
    takeable boolean NOT NULL,
    settled boolean NOT NULL DEFAULT false,
    PRIMARY KEY (session_id, item_id)
);
CREATE INDEX IF NOT EXISTS loot_item_sessions ON ows_loot.session_items (item_id);

-- Which parties' contracts were applied to a container, and by which session.
CREATE TABLE IF NOT EXISTS ows_loot.container_parties (
    container_id bigint NOT NULL REFERENCES ows_loot.containers ON DELETE CASCADE,
    party_id uuid NOT NULL,
    contract jsonb NOT NULL,
    members integer[] NOT NULL,
    session_id uuid,
    PRIMARY KEY (container_id, party_id)
);

-- A deleted character's sessions go with it, and what was reserved for it is free again.
CREATE OR REPLACE FUNCTION ows_loot.release_character() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    UPDATE ows_loot.container_items i SET reserved_for = NULL, reserved_party = NULL, reserved_at = NULL
    FROM ows_loot.containers c
    WHERE i.reserved_for = OLD.characterid AND c.container_id = i.container_id AND c.customer_guid = OLD.customerguid;
    RETURN OLD;
END
$$;
DROP TRIGGER IF EXISTS ows_loot_character_delete ON public.characters;
CREATE TRIGGER ows_loot_character_delete AFTER DELETE ON public.characters
FOR EACH ROW EXECUTE FUNCTION ows_loot.release_character();
COMMIT;
