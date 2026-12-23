-- Reviewed, explicit POST-migration step; never invoked by application startup.
-- Session settings below are mandatory guards.
-- No role/password creation, ownership transfer, migration, DROP or data mutation.
BEGIN;
DO $iva$
DECLARE
    owner_role text := current_setting('iva.roles.owner', true);
    migrator_role text := current_setting('iva.roles.migrator', true);
    app_role text := current_setting('iva.roles.app', true);
    expected_database text := current_setting('iva.roles.database', true);
    role_record record;
BEGIN
    IF current_setting('server_version_num')::int NOT BETWEEN 160000 AND 169999
       OR expected_database IS DISTINCT FROM current_database()
       OR current_database() IN ('postgres', 'template0', 'template1')
       OR owner_role IS NULL OR migrator_role IS NULL OR app_role IS NULL
       OR owner_role = migrator_role OR owner_role = app_role OR migrator_role = app_role
       OR current_user IS DISTINCT FROM owner_role THEN
        RAISE EXCEPTION 'IVA_ROLE_CONTEXT_REJECTED';
    END IF;

    IF (SELECT count(*) FROM pg_roles WHERE rolname IN (owner_role, migrator_role, app_role)) <> 3 THEN
        RAISE EXCEPTION 'IVA_ROLE_IDENTITIES_REJECTED';
    END IF;
    FOR role_record IN SELECT * FROM pg_roles WHERE rolname IN (owner_role, migrator_role, app_role) LOOP
        IF role_record.rolsuper OR role_record.rolcreatedb OR role_record.rolcreaterole
           OR role_record.rolreplication OR role_record.rolbypassrls
           OR role_record.rolcanlogin <> (role_record.rolname <> owner_role) THEN
            RAISE EXCEPTION 'IVA_ROLE_ATTRIBUTES_REJECTED';
        END IF;
    END LOOP;
    -- No inherited or SET-able side paths. Migrator can explicitly SET only owner.
    IF EXISTS (
        SELECT 1 FROM pg_auth_members m JOIN pg_roles member ON member.oid = m.member
        JOIN pg_roles parent ON parent.oid = m.roleid
        WHERE member.rolname IN (owner_role, migrator_role, app_role)
          AND NOT (member.rolname = migrator_role AND parent.rolname = owner_role
                   AND m.set_option AND NOT m.inherit_option AND NOT m.admin_option)
    ) OR NOT EXISTS (
        SELECT 1 FROM pg_auth_members m JOIN pg_roles member ON member.oid = m.member
        JOIN pg_roles parent ON parent.oid = m.roleid
        WHERE member.rolname = migrator_role AND parent.rolname = owner_role AND m.set_option
    ) THEN
        RAISE EXCEPTION 'IVA_ROLE_MEMBERSHIPS_REJECTED';
    END IF;
    IF (SELECT pg_get_userbyid(datdba) FROM pg_database WHERE datname = current_database()) <> owner_role
       OR (SELECT pg_get_userbyid(nspowner) FROM pg_namespace WHERE nspname = 'public') <> owner_role
       OR EXISTS (SELECT 1 FROM pg_namespace WHERE nspname NOT IN ('public', 'information_schema')
                  AND nspname NOT LIKE 'pg\_%' ESCAPE '\')
       OR EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                  WHERE n.nspname = 'public' AND (pg_get_userbyid(c.relowner) <> owner_role
                         OR c.relkind NOT IN ('r', 'p', 'S', 'i', 'I', 'v', 'm', 't')))
       OR EXISTS (SELECT 1 FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid
                  JOIN pg_namespace n ON n.oid = c.relnamespace
                  WHERE n.nspname = 'public' AND a.attacl IS NOT NULL)
       OR EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                  WHERE n.nspname = 'public') THEN
        -- Extra schemas, column grants or custom routines need a separate reviewed policy.
        RAISE EXCEPTION 'IVA_ROLE_OBJECTS_REJECTED';
    END IF;
    IF to_regclass('public."__EFMigrationsHistory"') IS NULL THEN
        RAISE EXCEPTION 'IVA_ROLE_MIGRATIONS_REQUIRED';
    END IF;

    EXECUTE format('REVOKE ALL ON DATABASE %I FROM PUBLIC, %I, %I', current_database(), app_role, migrator_role);
    EXECUTE format('GRANT CONNECT ON DATABASE %I TO %I, %I', current_database(), app_role, migrator_role);
    EXECUTE format('REVOKE ALL ON SCHEMA public FROM PUBLIC, %I, %I', app_role, migrator_role);
    EXECUTE format('GRANT USAGE ON SCHEMA public TO %I', app_role);
    EXECUTE format('REVOKE ALL ON ALL TABLES IN SCHEMA public FROM PUBLIC, %I, %I', app_role, migrator_role);
    EXECUTE format('REVOKE ALL ON ALL SEQUENCES IN SCHEMA public FROM PUBLIC, %I, %I', app_role, migrator_role);
    EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO %I', app_role);
    EXECUTE format('GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO %I', app_role);
    EXECUTE format('REVOKE ALL ON TABLE public."__EFMigrationsHistory" FROM %I', app_role);
    EXECUTE format('GRANT SELECT ON TABLE public."__EFMigrationsHistory" TO %I', app_role);

    -- Future objects fail closed until this step is rerun after migration. Never give
    -- blanket default DML: it could silently make a recreated history table writable.
    EXECUTE format('ALTER DEFAULT PRIVILEGES FOR ROLE %I REVOKE ALL ON TABLES FROM PUBLIC, %I, %I', owner_role, app_role, migrator_role);
    EXECUTE format('ALTER DEFAULT PRIVILEGES FOR ROLE %I IN SCHEMA public REVOKE ALL ON TABLES FROM PUBLIC, %I, %I', owner_role, app_role, migrator_role);
    EXECUTE format('ALTER DEFAULT PRIVILEGES FOR ROLE %I REVOKE ALL ON SEQUENCES FROM PUBLIC, %I, %I', owner_role, app_role, migrator_role);
    EXECUTE format('ALTER DEFAULT PRIVILEGES FOR ROLE %I IN SCHEMA public REVOKE ALL ON SEQUENCES FROM PUBLIC, %I, %I', owner_role, app_role, migrator_role);
    EXECUTE format('ALTER DEFAULT PRIVILEGES FOR ROLE %I REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC, %I, %I', owner_role, app_role, migrator_role);
END
$iva$;
COMMIT;
