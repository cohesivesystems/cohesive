CREATE TABLE meter (id integer PRIMARY KEY, site integer NOT NULL);
CREATE TABLE reading (id integer PRIMARY KEY CHECK (id >= 0), meter_id integer NOT NULL REFERENCES meter, channel text COLLATE "C" NOT NULL, units numeric(9,0) NOT NULL CHECK (units >= 0));
CREATE TABLE channel_rule (site integer NOT NULL, channel text COLLATE "C" NOT NULL, maximum numeric(9,0) NOT NULL, PRIMARY KEY (site, channel));
INSERT INTO meter VALUES (1, 7), (2, 7), (3, 7), (4, 8), (5, 7);
INSERT INTO channel_rule VALUES (7, 'power', 5), (7, 'heat', 2), (8, 'heat', 1), (8, 'spare', 0);
INSERT INTO reading VALUES
    (1, 1, 'power', 2), (2, 1, 'power', 3), (3, 1, 'heat', 2),
    (4, 2, 'power', 3), (5, 2, 'power', 3), (6, 2, 'heat', 1),
    (7, 3, 'power', 1), (8, 3, 'spare', 0), (9, 4, 'heat', 1);
