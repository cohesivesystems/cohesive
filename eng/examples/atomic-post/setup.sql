CREATE TABLE passes(id text, site text, code text NOT NULL, used boolean NOT NULL,
    observation_version bigint NOT NULL DEFAULT 0, PRIMARY KEY(site,id));
INSERT INTO passes(id,site,code,used) VALUES
    ('1','hall','blue',false), ('2','hall','red',false), ('3','hall','red',false);
