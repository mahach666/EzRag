-- VMW order tracking (schema vmw)
-- ord_state codes:
--   'WP'  waiting for parts
--   'HC'  held by the customer
--   'RL'  released to production
--   'XX'  never used, reserved
CREATE TABLE vmw_orders (
    ord_id      INTEGER PRIMARY KEY,
    customer    TEXT NOT NULL,
    ord_state   TEXT NOT NULL DEFAULT 'WP',
    promised_on DATE
);

CREATE INDEX ix_vmw_orders_state ON vmw_orders (ord_state);
