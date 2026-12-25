// SPDX-License-Identifier: MIT
// The cook's threads: a queue of tasks, which may add more, run on several threads while the caller waits; and a budget of bytes that
// keeps what they hold at once bounded. A thread that has nothing to do, or waits for the budget, counts as free: the block encoder
// takes it for the rows of a level (t_encode_spare).
#pragma once
#include <algorithm>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <deque>
#include <exception>
#include <functional>
#include <mutex>
#include <thread>
#include <vector>

#include "vfxcook.h"

namespace kvb {

class Tasks {
public:
    // threads: how many this queue keeps busy at most, the encoder's helpers included.
    explicit Tasks(unsigned threads) : threads_(threads ? threads : 1) {}
    std::atomic<int>& spare() { return spare_; }
    // first: before what is already queued (a short task that finishes something).
    void add(std::function<void()> task, bool first = false) {
        {
            std::lock_guard lk(mu_);
            if (first)
                queue_.push_front(std::move(task));
            else
                queue_.push_back(std::move(task));
        }
        work_.notify_one();
    }
    // Runs what is queued, and what the tasks add, until nothing is left. tick() runs on the caller's thread about once in `every` while
    // it waits (what it throws is dropped). A task that throws ends the run: those running finish, no other starts, and the first
    // thing thrown is thrown here. It starts no more threads than there are tasks queued (the rest is spare, for the encoder); a single
    // task without a tick, and all of them when no thread is to be had, run on the caller's (no tick then).
    void run(std::chrono::milliseconds every, const std::function<void()>& tick) {
        if (queue_.empty()) return;  // no thread of this queue runs yet: nothing to lock
        const auto wanted = static_cast<unsigned>(std::min<size_t>(threads_, queue_.size()));
        spare_ = static_cast<int>(threads_ - wanted);
        std::vector<std::thread> pool;
        if (wanted > 1 || tick) {
            pool.reserve(wanted);
            try {
                for (unsigned i = 0; i < wanted; ++i) pool.emplace_back([this] { work(); });
            } catch (...) {
            }
        }
        spare_ += static_cast<int>(wanted - (pool.empty() ? 1u : static_cast<unsigned>(pool.size())));
        if (pool.empty()) {
            work();
        } else {
            std::unique_lock lk(mu_);
            while (!done_.wait_for(lk, every, [this] { return finished(); })) {
                lk.unlock();
                try {
                    if (tick) tick();
                } catch (...) {
                }
                lk.lock();
            }
        }
        for (std::thread& t : pool) t.join();
        if (thrown_) std::rethrow_exception(thrown_);
    }

private:
    bool finished() const { return running_ == 0 && (thrown_ || queue_.empty()); }  // under mu_
    void work() {
        std::atomic<int>* const before = t_encode_spare;
        t_encode_spare = &spare_;
        std::unique_lock lk(mu_);
        for (;;) {
            if (!thrown_ && !queue_.empty()) {
                std::function<void()> task = std::move(queue_.front());
                queue_.pop_front();
                ++running_;
                lk.unlock();
                std::exception_ptr failed;
                try {
                    task();
                } catch (...) {
                    failed = std::current_exception();
                }
                task = nullptr;  // what it holds goes outside the lock
                lk.lock();
                --running_;
                if (failed && !thrown_) thrown_ = failed;
                if (finished()) {
                    work_.notify_all();
                    done_.notify_all();
                }
                continue;
            }
            if (finished()) break;
            ++spare_;
            work_.wait(lk, [this] { return (!thrown_ && !queue_.empty()) || finished(); });
            --spare_;
        }
        ++spare_;  // this thread is gone: the encoder may have its core
        t_encode_spare = before;
    }

    const unsigned threads_;
    std::mutex mu_;
    std::condition_variable work_, done_;
    std::deque<std::function<void()>> queue_;
    size_t running_ = 0;
    std::exception_ptr thrown_;
    std::atomic<int> spare_{0};
};

// At most `limit` bytes held at once by the tasks that ask; one that wants more than the limit gets it when it is alone.
class ByteBudget {
public:
    ByteBudget(size_t limit, std::atomic<int>& spare) : limit_(limit), spare_(spare) {}
    class Share {
    public:
        Share(ByteBudget& of, size_t bytes) : of_(of), bytes_(bytes) {
            std::unique_lock lk(of_.mu_);
            const auto fits = [this] { return of_.used_ == 0 || (of_.used_ <= of_.limit_ && bytes_ <= of_.limit_ - of_.used_); };
            if (!fits()) {
                ++of_.spare_;
                of_.freed_.wait(lk, fits);
                --of_.spare_;
            }
            of_.used_ += bytes_;
        }
        ~Share() {
            {
                std::lock_guard lk(of_.mu_);
                of_.used_ -= bytes_;
            }
            of_.freed_.notify_all();
        }
        Share(const Share&) = delete;
        Share& operator=(const Share&) = delete;

    private:
        ByteBudget& of_;
        const size_t bytes_;
    };

private:
    const size_t limit_;
    std::atomic<int>& spare_;
    std::mutex mu_;
    std::condition_variable freed_;
    size_t used_ = 0;
};

}  // namespace kvb
