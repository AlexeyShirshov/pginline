-- Test-only consumer fixture installation script (not shipped payload).
\echo Use "CREATE EXTENSION consumer_fixture" to load this file. \quit

CREATE FUNCTION consumer_fixture_value()
RETURNS text
AS '$libdir/consumer_fixture', 'consumer_fixture_value'
LANGUAGE C STRICT;
