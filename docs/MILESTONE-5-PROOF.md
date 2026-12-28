# Milestone 5: Proof

When this milestone is done, you have measured how your app behaves when many people compete for the same seats, and a stranger can run it with a few commands. It adds no features. It turns "I built a booking system" into something you can prove.

Before you start, [milestone 4](./MILESTONE-4-ASYNC.md) must be complete.

## Contents

1. [Scope](#1-scope)
2. [Flow](#2-flow)
3. [Step 1: Run the complete app with one command](#3-step-1-run-the-complete-app-with-one-command)
4. [Step 2: The load test](#4-step-2-the-load-test)
5. [Step 3: Check the database](#5-step-3-check-the-database)
6. [Step 4: Prove that the lock matters](#6-step-4-prove-that-the-lock-matters)
7. [Step 5: Write down the results](#7-step-5-write-down-the-results)
8. [Step 6: Build the images in CI](#8-step-6-build-the-images-in-ci)
9. [Step 7: README](#9-step-7-readme)
10. [Step 8: Resume and interview](#10-step-8-resume-and-interview)
11. [Done when](#11-done-when)
12. [Common mistakes](#12-common-mistakes)
13. [Questions to be ready for](#13-questions-to-be-ready-for)
14. [Update ARCHITECTURE.md](#14-update-architecturemd)

## 1. Scope

| In this milestone | Not needed |
|---|---|
| A load test where everyone wants the same seats | Testing with thousands of servers |
| SQL checks that find double bookings | Performance tuning, unless a test fails |
| The same test without the lock, for comparison | New features |
| A README with results, and a one-command start | Kubernetes |

## 2. Flow

```mermaid
flowchart TD
    start["Start the app in Docker<br/>with the fake gateway"] --> test["Run the k6 test"]
    test --> passed{"All k6 checks pass?"}
    passed -->|"No"| fix["Find the cause"]
    fix --> start
    passed -->|"Yes"| sql{"Do the SQL checks<br/>find a problem?"}
    sql -->|"Yes"| fix
    sql -->|"No"| remove["Remove the lock<br/>on a test branch"]
    remove --> again["Run the same test"]
    again --> caught{"Does it find<br/>double bookings?"}
    caught -->|"No"| weak["The test is too weak.<br/>Use more users"]
    weak --> again
    caught -->|"Yes"| write["Write down both results"]
```

## 3. Step 1: Run the complete app with one command

A stranger has no Razorpay keys, so the local demo uses the fake gateway. Commit this file as `.env.example`:

```ini
# For a local demo only. Never use these values on a server.
POSTGRES_PASSWORD=localdemo
JWT_KEY=local-demo-only-0123456789-0123456789
RAZORPAY_WEBHOOK_SECRET=local-demo-webhook-secret
PAYMENTS_PROVIDER=Fake
AUTH_LIMIT=1000
```

If you already have a `.env` for development, copy the missing lines into it instead of replacing it. Also stop the development containers with `docker compose --profile async down`, because both setups use port 8025. Your data is kept.

Then start everything:

```bash
cp .env.example .env
docker compose -f compose.prod.yaml up -d --build
```

**Check:** <http://localhost/api/health> says `Healthy`, and <http://localhost> shows the app.

To stop it, run `docker compose -f compose.prod.yaml down`. Adding `-v` also **deletes its data**.

## 4. Step 2: The load test

### How it works

In every round, all users ask for the same two seats at about the same time. One of them gets the seats, pays with a signed webhook and checks that the booking is confirmed. All the others get `409`.

With 200 users and 100 seats, that's 50 rounds and 10,000 attempts, for exactly 50 bookings.

**Everyone must want the same seats.** In a trial with random seats, the test passed even though the lock had been removed, because two people rarely wanted the same seat at the same moment.

### The script

Install k6. On Windows, use `winget install k6 --source winget`. For other systems, see the [k6 documentation](https://grafana.com/docs/k6/latest/set-up/install-k6/). Then save this as `load-tests/ticket-rush.js`:

```js
import http from 'k6/http';
import crypto from 'k6/crypto';
import { check } from 'k6';
import { Counter } from 'k6/metrics';

// In every round, all users ask for the same two seats at about the same time. Winners also pay.
// The API must run with Payments__Provider=Fake and the same webhook secret as this script.
const API = `${__ENV.API_URL || 'http://localhost:5080'}/api/v1`;
const SECRET = __ENV.WEBHOOK_SECRET;
const USERS = Number(__ENV.USERS || 200);
const SEATS = Number(__ENV.SEATS || 100); // Must be an even number.
const PASSWORD = 'load-test-password';

const bookings = new Counter('bookings_confirmed');
const conflicts = new Counter('seat_conflicts');

// 409 is the right answer for a seat that is taken, so it doesn't count as a failed request.
http.setResponseCallback(http.expectedStatuses(200, 201, 409));

export const options = {
  scenarios: {
    rush: { executor: 'per-vu-iterations', vus: USERS, iterations: SEATS / 2, maxDuration: '4m' },
  },
  thresholds: {
    checks: ['rate==1'],
    http_req_failed: ['rate==0'],
    'http_req_duration{name:hold}': ['p(95)<1000'],
  },
};

function post(path, body, token, extra = {}) {
  const headers = { 'Content-Type': 'application/json', ...extra.headers };
  if (token) headers.Authorization = `Bearer ${token}`;
  return http.post(`${API}${path}`, body ? JSON.stringify(body) : null, { headers, tags: extra.tags });
}

function logIn(role, name) {
  const account = { email: `${name}-${Date.now()}@example.com`, password: PASSWORD, role };
  post('/auth/register', account);
  return post('/auth/login', account).json('accessToken');
}

export function setup() {
  if (!SECRET) throw new Error('Set WEBHOOK_SECRET to the secret that the API uses.');

  const organiser = logIn('organiser', 'load-organiser');
  const sections = [{ name: 'Main', rows: [{ label: 'A', seats: SEATS }] }];
  const venueId = post('/venues', { name: 'Load test', city: 'Shillong', sections }, organiser).json('id');
  const startsAt = new Date(Date.now() + 30 * 24 * 3600 * 1000).toISOString();
  const eventId = post('/events', { venueId, title: `Load test ${Date.now()}`, startsAt }, organiser).json('id');
  post(`/events/${eventId}/publish`, { prices: [{ section: 'Main', price: 500 }] }, organiser);

  const seatIds = http.get(`${API}/events/${eventId}/seats`).json('seats').map((seat) => seat.id);
  const customers = [1, 2, 3, 4, 5].map((n) => logIn('customer', `load-customer-${n}`));
  console.log(`Event ${eventId}: ${USERS} users, ${seatIds.length} seats`);
  return { eventId, seatIds, customers };
}

export default function ({ eventId, seatIds, customers }) {
  const token = customers[__VU % customers.length];
  const seats = seatIds.slice(__ITER * 2, __ITER * 2 + 2);

  const hold = post(`/events/${eventId}/bookings`, { seatIds: seats }, token, {
    headers: { 'Idempotency-Key': `${__VU}-${__ITER}-${Date.now()}` },
    tags: { name: 'hold' },
  });
  check(hold, { 'hold gives 201 or 409': (r) => r.status === 201 || r.status === 409 });
  if (hold.status !== 201) {
    conflicts.add(1);
    return;
  }

  const bookingId = hold.json('id');
  const payment = post(`/bookings/${bookingId}/payment`, null, token, { tags: { name: 'start payment' } });
  const entity = { id: `pay_${bookingId}`, order_id: payment.json('orderId'), amount: payment.json('amount'), status: 'captured' };
  const body = JSON.stringify({ event: 'payment.captured', payload: { payment: { entity } } });
  http.post(`${API}/webhooks/razorpay`, body, {
    headers: {
      'Content-Type': 'application/json',
      'X-Razorpay-Signature': crypto.hmac('sha256', SECRET, body, 'hex'),
      'X-Razorpay-Event-Id': `evt_${bookingId}`,
    },
    tags: { name: 'webhook' },
  });

  const result = http.get(`${API}/bookings/${bookingId}`, {
    headers: { Authorization: `Bearer ${token}` },
    tags: { name: 'get booking' },
  });
  if (check(result, { 'a paid booking is confirmed': (r) => r.json('status') === 'confirmed' })) bookings.add(1);
}
```

### Run it

```bash
k6 run -e API_URL=http://localhost -e WEBHOOK_SECRET=local-demo-webhook-secret -e USERS=200 -e SEATS=100 load-tests/ticket-rush.js
```

| Result | Expected |
|---|---|
| `bookings_confirmed` | 50, which is half the number of seats |
| `seat_conflicts` | 9,950, which is all other attempts |
| `checks` | 100% |
| `http_req_failed` | 0%. A `409` doesn't count as failed here |
| `http_req_duration{name:hold}` | Your own number. Look at `p(95)` |

`p(95)` means that 95% of the requests were faster than this.

Start with `-e USERS=20 -e SEATS=10` to see that everything works, then go up.

## 5. Step 3: Check the database

k6 only sees the answers. The database shows what really happened. The script prints the event ID, so put it into these queries:

```sql
-- Seats that were given to more than one booking. This must return no rows.
SELECT bs.event_seat_id, count(*) AS bookings
FROM booking_seats bs
JOIN bookings b ON b.id = bs.booking_id
WHERE b.event_id = 'EVENT_ID'
GROUP BY bs.event_seat_id
HAVING count(*) > 1;

-- Payments that had to be refunded. This must be 0.
SELECT count(*)
FROM payments p
JOIN bookings b ON b.id = p.booking_id
WHERE b.event_id = 'EVENT_ID' AND p.status IN ('refund_pending', 'refunded');
```

Open a database prompt with:

```bash
docker compose -f compose.prod.yaml exec postgres psql -U oneseat -d oneseat
```

In this test nobody cancels, and it ends before any hold runs out. So each seat may appear in only one booking.

**Don't check only confirmed bookings.** The payment step refuses a booking that lost its seats, so it hides a broken lock. The customer still saw "booked" and then lost the seats.

## 6. Step 4: Prove that the lock matters

A test that has never failed proves little. Run it once without the lock:

1. Create a branch that you'll never merge: `git switch -c experiment/no-lock`.
2. In `BookingStore.HoldAsync`, delete the line `FOR UPDATE`.
3. Run `docker compose -f compose.prod.yaml up -d --build`, then the load test and the SQL checks.
4. Go back with `git switch main`, build again, and run everything once more.

This is what a small trial showed, with 40 users, 30 seats and 600 attempts:

| | With the lock | Without the lock |
|---|---|---|
| Bookings confirmed | 15 | 15 |
| Seats given to more than one booking | **0** | **28** |
| Failed k6 checks | 0 | 64 |
| Double bookings found when checking only confirmed ones | 0 | 0 |

Your numbers will be different. The last row shows why the query in step 3 looks at all bookings.

## 7. Step 5: Write down the results

Save them in `load-tests/RESULTS.md`:

| | Run 1 | Run 2 | Run 3 |
|---|---|---|---|
| Date and commit | | | |
| Computer (processor, memory) | | | |
| Users, seats, attempts | | | |
| Bookings confirmed | | | |
| Seats given to more than one booking | | | |
| Hold requests, `p(95)` | | | |

Keep the numbers honest:

- Run the test three times, and use the middle result.
- Say where it ran. k6 and the app on one laptop is fine, if you say so.
- Never mention a number that you didn't measure yourself.

## 8. Step 6: Build the images in CI

A Dockerfile that nobody builds breaks without anyone noticing. Add this job to `.github/workflows/ci.yml`:

```yaml
  images:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v7
      - run: cp .env.example .env
      - run: docker compose -f compose.prod.yaml build
```

Docker Compose needs `.env`, because the file has required settings, even for a build.

## 9. Step 7: README

Many visitors read only the first screen, so put the best things first:

| # | Section | Content |
|---|---|---|
| 1 | Title and one sentence | "A ticket booking platform that never sells a seat twice, even when hundreds of people want it at once." |
| 2 | Links | Live demo, a demo login, CI badge |
| 3 | Picture | A short GIF of two browsers competing for one seat |
| 4 | The problem and the solution | Five sentences and the "two customers, one seat" diagram from milestone 2 |
| 5 | Results | The table from step 4, with a link to `RESULTS.md` |
| 6 | Architecture | The system overview diagram, with links to `docs/` |
| 7 | Run it yourself | The commands from step 1, then the k6 command |
| 8 | Decisions | Three trade-offs, such as PostgreSQL locks instead of Redis |
| 9 | What I would do next | For example, refunds for confirmed bookings |

Say clearly that payments run in **test mode**.

**Check:** ask a friend to follow the README on their own computer, without your help. Fix every place where they get stuck.

## 10. Step 8: Resume and interview

### Resume

Replace the brackets with your own measured numbers:

> Built a ticket booking platform with .NET 10, PostgreSQL and Angular. In load tests, **[200]** concurrent users made **[10,000]** booking attempts for **[100]** seats with **zero** double bookings, using row-level locks and idempotent payment processing.

> Sent ticket emails through a transactional outbox and Kafka, so that confirmed bookings keep their email when Kafka or the mail server is down.

### Interview

Practise telling this in two minutes:

1. **Problem:** many people want the same seat at the same moment.
2. **Solution:** lock the seats in a fixed order, check them, and hold them in one short transaction.
3. **Proof:** the load test finds no double bookings. Without the lock, the same test finds many.
4. **Hard part:** the payment can arrive after the hold ended. It's confirmed only if the booking still owns its seats, and refunded otherwise.
5. **Trade-off:** requests for the same seat wait for each other, so the transaction must stay short.

## 11. Done when

- [ ] The load test passes three times in a row with your final numbers.
- [ ] Both SQL checks find no problem.
- [ ] You ran the test without the lock and saw double bookings.
- [ ] `RESULTS.md` says when, where and with which commit you measured.
- [ ] CI builds all images.
- [ ] Someone else started the app and repeated the load test, using only your README.
- [ ] The live demo works on a phone.

## 12. Common mistakes

| Problem | Cause | Fix |
|---|---|---|
| The test passes without the lock | Users pick random seats, or there are too few users | Let everyone ask for the same seats, and use more users |
| Every hold gives `401` or the setup fails | The login limit stopped the setup | Set `AUTH_LIMIT=1000` in the local `.env`, or wait a minute between runs |
| Webhooks give `400` | k6 and the API use different secrets | Use the value from `.env` |
| `order_id` is missing in the webhook | The app uses the real gateway | Set `PAYMENTS_PROVIDER=Fake` for the test |
| `too many clients already` | The app opened more connections than PostgreSQL allows | Keep `Maximum Pool Size=40` in the connection string |
| The numbers change a lot between runs | Other programs are using the computer | Close them, and use the middle of three runs |

Never run the load test against the public demo. It slows the demo down for others, and your provider may block you.

## 13. Questions to be ready for

- **How do you know the test works?** I removed the lock and saw it fail.
- **What limits the speed?** Requests for the same seats wait for each other, so the length of the transaction decides. Requests for different seats don't wait.
- **What would you do with 100 times more users?** First, measure. Then run several copies of the API, because it keeps no state. After that, let people wait in a queue before the sale, so that fewer requests reach the database.
- **Would you still use one database?** Yes, for a long time. One event is sold in one place, so a very large system could split the data by event.
- **What was the hardest bug?** Prepare your own answer. Something you noted during the failure drills is ideal.

## 14. Update ARCHITECTURE.md

In section 13, replace "Check after a load test" with the two queries from [step 3](#5-step-3-check-the-database). The old query looks only at confirmed bookings, so it can't find a broken lock.
