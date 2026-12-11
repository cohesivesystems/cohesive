CREATE TABLE meter (id integer PRIMARY KEY, site integer NOT NULL);
CREATE TABLE reading (id integer PRIMARY KEY CHECK (id >= 0), meter_id integer NOT NULL REFERENCES meter, units numeric(9,0) NOT NULL);
INSERT INTO meter VALUES (1, 7), (2, 8);
INSERT INTO reading VALUES (1, 1, 2), (2, 1, 3), (3, 2, 11);
