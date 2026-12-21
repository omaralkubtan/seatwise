-- Demo identities. The first two can be selected in the UI.
INSERT INTO students VALUES (1,'Alex Morgan','alex@example.test'),(2,'Jamie Lee','jamie@example.test')
ON CONFLICT DO NOTHING;
INSERT INTO students
SELECT i, (ARRAY['Nora','Leo','Maya','Owen','Zoe','Liam','Ava','Eli'])[(i % 8)+1] || ' ' ||
          (ARRAY['Patel','Wong','Diaz','Evans','Khan','Cole','Park','Reed'])[(i / 8)+1],
       'student' || i || '@example.test'
FROM generate_series(3, 63) i ON CONFLICT DO NOTHING;

-- Generate a rolling sample on startup. Only seed bookings for newly created sessions.
WITH subjects(n,subject,question,capacity,taken,fee) AS (VALUES
    (0,'Mathematics','Solve 3x + 5 = 20. Show your steps.',30,18,45),
    (1,'Physics','How does mass affect acceleration under a constant force?',24,21,50),
    (2,'Computer Science','Explain how a stack differs from a queue.',40,17,60),
    (3,'Chemistry','Why does an ionic compound conduct electricity when molten?',25,25,50),
    (4,'English Literature','Give an example of a metaphor and explain its effect.',20,12,35),
    (5,'Biology','Describe the role of chlorophyll in photosynthesis.',32,16,40)
), samples AS (
    SELECT subject,question,capacity,taken,fee,
           date_trunc('day',now(),'UTC') + (d + 1)*interval '24 hours' +
           (9 + (n%3)*3)*interval '1 hour' AS start_time
    FROM generate_series(0,7) d JOIN subjects ON n/3 = (d + COALESCE(
        (SELECT (now() AT TIME ZONE 'UTC')::date - (min(starts_at) AT TIME ZONE 'UTC')::date
         FROM sessions WHERE subject='Data Structures'), 0))%2
    UNION ALL
    SELECT 'Data Structures','Explain one benefit and one cost of using a hash table.',
           40,25,45,date_trunc('day',now(),'UTC')
), added AS (
    INSERT INTO sessions(subject,starts_at,ends_at,capacity,fee,question)
    SELECT subject,start_time,start_time +
        CASE WHEN subject='Data Structures' THEN interval '24 hours' ELSE interval '2 hours' END,
        capacity,fee,question FROM samples ORDER BY start_time
    ON CONFLICT DO NOTHING RETURNING *
), enrolled AS (
    INSERT INTO bookings(session_id,student_id,status,expires_at)
    SELECT a.id,i,'confirmed',a.starts_at
    FROM added a JOIN samples s ON s.start_time=a.starts_at AND s.subject=a.subject
    CROSS JOIN LATERAL generate_series(1,s.taken) i
    WHERE a.subject='Data Structures'
    UNION ALL
    SELECT a.id,i+2,'confirmed',a.starts_at
    FROM added a JOIN samples s ON s.start_time=a.starts_at AND s.subject=a.subject
    CROSS JOIN LATERAL generate_series(1,s.taken) i
    WHERE a.subject<>'Data Structures'
    RETURNING *
)
INSERT INTO submissions(booking_id,answer)
SELECT e.id,'Example answer' FROM enrolled e JOIN added a ON a.id=e.session_id
WHERE a.subject='Data Structures' AND student_id%4=0;
