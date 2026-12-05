#ifndef _RUNECLR_DEADLINE_H
#define _RUNECLR_DEADLINE_H
#include <atomic>

#ifdef TARGET_UNIX
#include <time.h>
#endif

class RuneCLRDeadline
{
public:
    explicit RuneCLRDeadline(bool ownerCounters = false) noexcept : m_ownerCounters(ownerCounters) {}
    bool Enabled() const noexcept { return m_interval != 0; }
    LONG Failure() const noexcept { return VolatileLoad(&m_failure); }
    INT64 Query(INT32 field) const noexcept
    {
        switch (field)
        {
            case 0: return m_frequency;
            case 1: return m_ownerCounters ? m_ownerChecks.load(std::memory_order_acquire) : InterlockedCompareExchange64(&m_checks, 0, 0);
            case 2: return m_ownerCounters ? m_ownerAdmitted.load(std::memory_order_acquire) : InterlockedCompareExchange64(&m_admitted, 0, 0);
            case 3: return VolatileLoad(&m_active);
            case 4: return m_interval;
            case 5: return m_token;
            case 6: return Failure();
            default: return -1;
        }
    }
    bool Configure(INT64 duration100ns, INT32 interval) noexcept
    {
        if (Enabled() || duration100ns <= 0 || (interval != 1 && interval != 100 && interval != 1000))
            return false;
        INT64 frequency;
        if (!Frequency(frequency)) return false;
        const INT64 denominator = 10000000;
        INT64 seconds = duration100ns / denominator;
        INT64 remainder = duration100ns % denominator;
        if (seconds > INT64_MAX / frequency || remainder > (INT64_MAX - denominator + 1) / frequency)
            return false;
        INT64 fractional = (remainder * frequency + denominator - 1) / denominator;
        INT64 whole = seconds * frequency;
        if (whole > INT64_MAX - fractional || whole + fractional <= 0) return false;
        m_frequency = frequency;
        m_duration = whole + fractional;
        m_interval = interval;
        return true;
    }
    INT64 Begin(void* owner) noexcept
    {
        if (!Enabled() || Failure() != 0 || InterlockedCompareExchange(&m_active, -1, 0) != 0)
        { Fail(4); return 0; }
        if (m_token == INT64_MAX || !Now(m_start))
        { Fail(3); InterlockedExchange(&m_active, 0); return 0; }
        m_last = m_start;
        m_owner = owner;
        m_pending = 0;
        ++m_token;
        InterlockedExchange(&m_active, 1);
        return m_token;
    }
    bool End(void* owner, INT64 token) noexcept
    {
        if (VolatileLoad(&m_active) != 1 || owner != m_owner || token != m_token)
        { Fail(4); return false; }
        bool result = Poll(owner);
        InterlockedExchange(&m_active, 0);
        return result;
    }
    bool Admit(void* owner, bool boundary) noexcept
    {
        if (!Enabled()) return true;
        if (Failure() != 0) return false;
        if (VolatileLoad(&m_active) != 1 || owner != m_owner) { Fail(4); return false; }
        if (boundary || ++m_pending >= m_interval)
        {
            m_pending = 0;
            if (!Poll(owner)) return false;
        }
        if (m_ownerCounters) IncrementOwnerCounter(m_ownerAdmitted);
        else InterlockedIncrement64(&m_admitted);
        return true;
    }
private:
    static void IncrementOwnerCounter(std::atomic<INT64>& counter) noexcept
    {
        INT64 value = counter.load(std::memory_order_acquire);
        counter.store(value == INT64_MAX ? INT64_MIN : value + 1, std::memory_order_release);
    }
    void Fail(LONG reason) noexcept { InterlockedCompareExchange(&m_failure, reason, 0); }
    bool Poll(void* owner) noexcept
    {
        if (Failure() != 0) return false;
        if (owner != m_owner) { Fail(4); return false; }
        INT64 now;
        if (m_ownerCounters) IncrementOwnerCounter(m_ownerChecks);
        else InterlockedIncrement64(&m_checks);
        if (!Now(now) || now < m_last || now < m_start) { Fail(3); return false; }
        m_last = now;
        if (now - m_start >= m_duration) { Fail(2); return false; }
        return true;
    }
    static bool Frequency(INT64& frequency) noexcept
    {
#ifdef TARGET_WINDOWS
        LARGE_INTEGER value;
        if (!QueryPerformanceFrequency(&value) || value.QuadPart <= 0) return false;
        frequency = value.QuadPart;
#else
        frequency = 1000000000;
#endif
        return true;
    }
    static bool Now(INT64& ticks) noexcept
    {
#ifdef TARGET_WINDOWS
        LARGE_INTEGER value;
        if (!QueryPerformanceCounter(&value) || value.QuadPart < 0) return false;
        ticks = value.QuadPart;
#else
        struct timespec value;
#ifdef __APPLE__
        const clockid_t clock = CLOCK_UPTIME_RAW;
#else
        const clockid_t clock = CLOCK_MONOTONIC;
#endif
        if (clock_gettime(clock, &value) != 0 || value.tv_sec < 0 || value.tv_nsec < 0 || value.tv_nsec >= 1000000000 ||
            value.tv_sec > (INT64_MAX - value.tv_nsec) / 1000000000) return false;
        ticks = value.tv_sec * INT64_C(1000000000) + value.tv_nsec;
#endif
        return true;
    }
    INT32 m_interval = 0;
    volatile LONG m_failure = 0;
    volatile LONG m_active = 0;
    void* m_owner = nullptr;
    INT64 m_frequency = 0;
    INT64 m_duration = 0;
    INT64 m_start = 0;
    INT64 m_last = 0;
    INT64 m_token = 0;
    INT32 m_pending = 0;
    mutable volatile LONGLONG m_checks = 0;
    mutable volatile LONGLONG m_admitted = 0;
    const bool m_ownerCounters;
    alignas(8) std::atomic<INT64> m_ownerChecks{0};
    alignas(8) std::atomic<INT64> m_ownerAdmitted{0};
    static_assert(std::atomic<INT64>::is_always_lock_free);
};
#endif
