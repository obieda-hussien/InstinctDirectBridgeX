//! Retry, backoff, a circuit breaker and a heartbeat: the layer above the session.
//!
//! The SDK's client half (`omni-link-transport`, `ReliableClient.kt`) backs off from 500 ms to 30 s with a multiplier
//! of 2.0 and 20 % jitter, opens a breaker after five consecutive failures for thirty seconds, and pings every fifteen
//! seconds with a five second timeout. These are the same policies with the same numbers, so both ends behave the same
//! way when a link goes bad.
//!
//! None of it decides anything about who may connect. Trust belongs to the session, and nothing here reads or writes
//! it: this layer only decides how long to wait and when to stop.

use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use crate::omnilink::multiplex::Multiplexed;
use crate::omnilink::TransportMessage;

/// The same shape and the same defaults as the SDK's `RetryPolicy`.
#[derive(Debug, Clone, Copy)]
pub struct RetryPolicy {
    pub initial: Duration,
    pub max: Duration,
    pub multiplier: f64,
    pub jitter_ratio: f64,
}

impl Default for RetryPolicy {
    fn default() -> Self {
        Self {
            initial: Duration::from_millis(500),
            max: Duration::from_millis(30_000),
            multiplier: 2.0,
            jitter_ratio: 0.20,
        }
    }
}

impl RetryPolicy {
    /// The wait before `attempt` (1 is the first retry). Jitter is drawn from `random_unit` in 0..=1, so the curve can
    /// be tested without a clock and without a random source.
    pub fn delay_for_attempt(&self, attempt: u32, random_unit: f64) -> Duration {
        let attempt = attempt.max(1) as i32;
        let base = ((self.initial.as_millis() as f64) * self.multiplier.powi(attempt - 1))
            .min(self.max.as_millis() as f64);
        if base == 0.0 || self.jitter_ratio == 0.0 {
            return Duration::from_millis(base as u64);
        }
        let unit = random_unit.clamp(0.0, 1.0);
        let jitter = base * self.jitter_ratio * ((unit * 2.0) - 1.0);
        Duration::from_millis((base + jitter).clamp(0.0, self.max.as_millis() as f64) as u64)
    }

    pub fn delay(&self, attempt: u32) -> Duration {
        self.delay_for_attempt(attempt, next_unit())
    }
}

/// A xorshift64* generator, because the alternative is a dependency for four lines of arithmetic. Seeded once from the
/// clock; the state is a single word, so two threads drawing at the same time can only make the sequence less random,
/// never wrong.
static RANDOM: AtomicU64 = AtomicU64::new(0);

fn next_unit() -> f64 {
    let mut seed = RANDOM.load(Ordering::Relaxed);
    if seed == 0 {
        seed = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|elapsed| elapsed.as_nanos() as u64)
            .unwrap_or(0x9E37_79B9_7F4A_7C15)
            | 1;
    }
    let mut x = seed;
    x ^= x >> 12;
    x ^= x << 25;
    x ^= x >> 27;
    let next = x.wrapping_mul(0x2545_F491_4F6C_DD1D);
    RANDOM.store(next, Ordering::Relaxed);
    (next >> 11) as f64 / (1u64 << 53) as f64
}

/// Five consecutive failures open it for thirty seconds, as the SDK's `CircuitBreakerPolicy` does. The point is not to
/// protect the peer; it is to stop this side from turning a dead link into a busy loop.
#[derive(Debug)]
pub struct CircuitBreaker {
    threshold: u32,
    open_duration: Duration,
    consecutive_failures: u32,
    opened_at: Option<Instant>,
}

impl Default for CircuitBreaker {
    fn default() -> Self {
        Self::new(5, Duration::from_millis(30_000))
    }
}

impl CircuitBreaker {
    pub fn new(threshold: u32, open_duration: Duration) -> Self {
        Self { threshold: threshold.max(1), open_duration, consecutive_failures: 0, opened_at: None }
    }

    /// Whether a call may go out now. A breaker whose window has passed closes itself here rather than on a timer.
    pub fn allow(&mut self, now: Instant) -> bool {
        match self.opened_at {
            Some(opened) if now.duration_since(opened) < self.open_duration => false,
            Some(_) => {
                self.opened_at = None;
                self.consecutive_failures = 0;
                true
            }
            None => true,
        }
    }

    pub fn record_success(&mut self) {
        self.consecutive_failures = 0;
        self.opened_at = None;
    }

    /// Returns true when this failure is the one that opened the breaker.
    pub fn record_failure(&mut self, now: Instant) -> bool {
        self.consecutive_failures += 1;
        if self.consecutive_failures >= self.threshold && self.opened_at.is_none() {
            self.opened_at = Some(now);
            return true;
        }
        false
    }

    pub fn consecutive_failures(&self) -> u32 {
        self.consecutive_failures
    }

    pub fn is_open(&self, now: Instant) -> bool {
        match self.opened_at {
            Some(opened) => now.duration_since(opened) < self.open_duration,
            None => false,
        }
    }
}

/// The SDK's `HeartbeatPolicy` numbers.
#[derive(Debug, Clone, Copy)]
pub struct HeartbeatPolicy {
    pub interval: Duration,
    pub timeout: Duration,
}

impl Default for HeartbeatPolicy {
    fn default() -> Self {
        Self { interval: Duration::from_millis(15_000), timeout: Duration::from_millis(5_000) }
    }
}

/// Pings the peer on its own thread and closes the session when a pong does not come back in time.
///
/// A half-open socket never reports an error by itself: the machine slept, the network went away, and writes go into a
/// buffer while reads block. The ping is the only thing that notices, which is why it runs here rather than in the
/// application.
pub fn spawn_heartbeat(link: Arc<Multiplexed>, policy: HeartbeatPolicy) -> std::thread::JoinHandle<()> {
    std::thread::spawn(move || {
        while link.is_open() {
            std::thread::sleep(policy.interval);
            if !link.is_open() {
                break;
            }
            match link.ping(policy.timeout) {
                Ok(round_trip) => println!("HEARTBEAT ok rttMs={}", round_trip),
                Err(error) => {
                    println!(
                        "HEARTBEAT missed after {}ms: {}; closing the session",
                        policy.timeout.as_millis(),
                        error
                    );
                    link.close();
                    break;
                }
            }
        }
        println!("HEARTBEAT stopped");
    })
}

/// A request that went out, and how many attempts it took.
pub struct Retried {
    pub answer: TransportMessage,
    pub attempts: u32,
}

/// Asks the peer something, retrying only what a retry can fix.
///
/// A transport failure is retried with backoff. A refusal is not: an answer that came back saying no is a sentence the
/// caller sees, and asking again would only make the same no arrive later. Each attempt carries its own correlation id,
/// because the id identifies this attempt and not the intention.
#[allow(clippy::too_many_arguments)]
pub fn retry_request(
    link: &Multiplexed,
    breaker: &Mutex<CircuitBreaker>,
    policy: &RetryPolicy,
    capability: &str,
    correlation_prefix: &str,
    payload: Vec<u8>,
    metadata: Vec<(String, String)>,
    attempts: u32,
    timeout: Duration,
) -> Result<Retried, String> {
    let attempts = attempts.max(1);
    let mut last = String::new();
    for attempt in 1..=attempts {
        {
            let mut guard = breaker.lock().map_err(|_| "the circuit breaker lock was poisoned".to_string())?;
            if !guard.allow(Instant::now()) {
                return Err(format!(
                    "the circuit is open after {} consecutive failures; the last was: {}",
                    guard.consecutive_failures(),
                    last
                ));
            }
        }
        let correlation_id = format!("{}-a{}", correlation_prefix, attempt);
        match link.request(capability, &correlation_id, payload.clone(), metadata.clone(), timeout) {
            Ok(answer) => {
                if let Ok(mut guard) = breaker.lock() {
                    guard.record_success();
                }
                return Ok(Retried { answer, attempts: attempt });
            }
            Err(error) => {
                last = error.to_string();
                let opened = breaker.lock().map(|mut guard| guard.record_failure(Instant::now())).unwrap_or(false);
                if opened {
                    println!("BREAKER open after {} consecutive failures", attempts);
                }
                if attempt == attempts {
                    break;
                }
                let delay = policy.delay(attempt);
                println!("RETRY attempt={} failed: {}; waiting {}ms", attempt, last, delay.as_millis());
                std::thread::sleep(delay);
            }
        }
    }
    println!("RETRY giving up after {} attempts: {}", attempts, last);
    Err(last)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn millis(duration: Duration) -> u64 {
        duration.as_millis() as u64
    }

    #[test]
    fn the_delay_doubles_from_the_initial_value() {
        let policy = RetryPolicy { jitter_ratio: 0.0, ..RetryPolicy::default() };
        assert_eq!(millis(policy.delay_for_attempt(1, 0.5)), 500);
        assert_eq!(millis(policy.delay_for_attempt(2, 0.5)), 1_000);
        assert_eq!(millis(policy.delay_for_attempt(3, 0.5)), 2_000);
        assert_eq!(millis(policy.delay_for_attempt(7, 0.5)), 30_000);
    }

    #[test]
    fn the_delay_never_passes_the_maximum() {
        let policy = RetryPolicy::default();
        for attempt in 1..40 {
            assert!(policy.delay_for_attempt(attempt, 1.0) <= policy.max);
            assert!(policy.delay_for_attempt(attempt, 0.0) <= policy.max);
        }
    }

    #[test]
    fn jitter_stays_inside_the_ratio() {
        let policy = RetryPolicy::default();
        let base = millis(policy.delay_for_attempt(1, 0.5));
        let low = millis(policy.delay_for_attempt(1, 0.0));
        let high = millis(policy.delay_for_attempt(1, 1.0));
        assert_eq!(base, 500);
        assert!((400..=500).contains(&low), "low was {}", low);
        assert!((500..=600).contains(&high), "high was {}", high);
        // A random unit outside the range is clamped rather than trusted.
        assert_eq!(millis(policy.delay_for_attempt(1, -3.0)), low);
        assert_eq!(millis(policy.delay_for_attempt(1, 9.0)), high);
    }

    #[test]
    fn the_breaker_opens_at_the_threshold_and_closes_after_the_window() {
        let mut breaker = CircuitBreaker::new(3, Duration::from_millis(100));
        let start = Instant::now();
        assert!(breaker.allow(start));
        assert!(!breaker.record_failure(start));
        assert!(!breaker.record_failure(start));
        assert!(breaker.record_failure(start), "the third failure is the one that opens it");
        assert!(!breaker.allow(start));
        assert!(breaker.is_open(start));
        let later = start + Duration::from_millis(150);
        assert!(!breaker.is_open(later));
        assert!(breaker.allow(later), "the window has passed, so it closes itself");
        assert_eq!(breaker.consecutive_failures(), 0);
    }

    #[test]
    fn a_success_resets_the_count() {
        let mut breaker = CircuitBreaker::new(2, Duration::from_secs(30));
        let now = Instant::now();
        assert!(!breaker.record_failure(now));
        breaker.record_success();
        assert!(!breaker.record_failure(now), "one failure after a success is not two in a row");
        assert!(!breaker.is_open(now));
    }
}
