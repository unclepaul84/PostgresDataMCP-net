CREATE TABLE products (
    id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    name text NOT NULL,
    price numeric NOT NULL
);
COMMENT ON SCHEMA public IS '@mcp.instructions Use product tools to inspect the catalog.';
COMMENT ON TABLE products IS 'Product catalog.
@mcp.query.description Search the product catalog by name or price.';
COMMENT ON COLUMN products.name IS 'Product name.';
CREATE FUNCTION product_count() RETURNS bigint LANGUAGE sql STABLE AS $$
    SELECT count(*) FROM products
$$;
