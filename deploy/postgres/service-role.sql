-- The PostgreSQL image reads this once, when it creates the database.
-- The service owns nothing. The upgrade grants it the rights it needs.
\getenv password PORTAQOR_SERVICE_PASSWORD
CREATE ROLE portaqor_service LOGIN PASSWORD :'password';
