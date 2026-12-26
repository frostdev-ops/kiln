// SPDX-License-Identifier: MIT
// kiln.assets: the worker threads that answer the game's reads of blobs that are in files (hooks.cpp), so a slow drive
// never holds the game's own thread. Portable C++20.
#pragma once
#include <chrono>
#include <condition_variable>
#include <deque>
#include <functional>
#include <mutex>
#include <thread>

namespace ka {

class ReadQueue {
    std::mutex mu_;
    std::condition_variable work_, idle_;
    std::deque<std::function<void()>> jobs_;
    unsigned workers_ = 0, running_ = 0;

    void run() {
        std::unique_lock lock(mu_);
        for (;;) {
            work_.wait(lock, [this] { return !jobs_.empty(); });
            std::function<void()> job = std::move(jobs_.front());
            jobs_.pop_front();
            ++running_;
            lock.unlock();
            job();
            job = nullptr;  // what it holds (open files) goes before the queue says it is idle
            lock.lock();
            if (!--running_ && jobs_.empty()) idle_.notify_all();
        }
    }

public:
    static constexpr unsigned kWorkers = 4;  // one slow or stuck read leaves three

    // Runs `job` on a worker; the threads start with the first job. False: no thread could be started, nothing was taken.
    bool post(std::function<void()>& job) {
        std::lock_guard lock(mu_);
        while (workers_ < kWorkers) {
            try {
                std::thread([this] { run(); }).detach();
            } catch (...) {
                break;
            }
            ++workers_;
        }
        if (!workers_) return false;
        jobs_.push_back(std::move(job));
        work_.notify_one();
        return true;
    }
    // Waits until nothing is queued or running, at most `limit`. False: still busy.
    bool drain(std::chrono::milliseconds limit) {
        std::unique_lock lock(mu_);
        return idle_.wait_for(lock, limit, [this] { return jobs_.empty() && !running_; });
    }
};

// The process's: never destroyed (its threads wait on it until the process ends).
inline ReadQueue& read_queue() {
    static ReadQueue* const q = new ReadQueue;
    return *q;
}

}  // namespace ka
