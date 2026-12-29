#pragma once

#include <array>
#include <bit>
#include <charconv>
#include <chrono>
#include <cstdint>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <string_view>
#include <utility>
#include <vector>

using Clock = std::chrono::steady_clock;
using Nanoseconds = std::chrono::nanoseconds;
struct Velocity { std::int32_t value; };
struct Position { std::int32_t value; };
struct Health { std::int32_t value; };
struct Entry { std::int32_t id, value; };
static_assert(sizeof(Entry) == 8);

struct Fixture {
    std::int32_t universe;
    std::array<std::vector<Entry>, 3> columns;
    int iterations;
};

inline Fixture load(int argc, char **argv) {
    if (argc != 3) throw std::runtime_error("usage: executable <fixture.bin> <iterations>");
    std::string_view arg(argv[2]);
    int iterations;
    const auto end = arg.data() + arg.size();
    const auto [ptr, ec] = std::from_chars(arg.data(), end, iterations);
    if (ec != std::errc{} || ptr != end || iterations < 1 || iterations > 4096)
        throw std::runtime_error("iterations must be an integer from 1 to 4096");

    std::ifstream file(argv[1], std::ios::binary);
    std::array<std::int32_t, 4> header{};
    if (!file.read(reinterpret_cast<char *>(header.data()), sizeof(header)))
        throw std::runtime_error("cannot read fixture header");
    const auto universe = header[0];
    if (universe < 0 || universe > (1 << 21))
        throw std::runtime_error("invalid universe");

    std::array<std::vector<Entry>, 3> columns;
    for (std::size_t i = 0; i < columns.size(); ++i) {
        auto &column = columns[i];
        const auto count = header[i + 1];
        if (count < 0 || count > universe) throw std::runtime_error("invalid column length");
        column.resize(count);
        if (count && !file.read(reinterpret_cast<char *>(column.data()), count * sizeof(Entry)))
            throw std::runtime_error("truncated column");
        std::vector<bool> seen(universe);
        for (const auto &entry : column) {
            if (entry.id < 0 || entry.id >= universe || seen[entry.id])
                throw std::runtime_error("invalid or duplicate entity ID");
            seen[entry.id] = true;
        }
    }
    if (file.peek() != std::ifstream::traits_type::eof() || file.bad())
        throw std::runtime_error("invalid fixture end");

    return {universe, std::move(columns), iterations};
}

template<class Query>
void measure(const char *engine, Nanoseconds build, std::size_t hits, int iterations, Query query) {
    const auto batch = [&]() {
        std::uint64_t sum = 0;
        for (int i = 0; i < iterations; ++i) {
            // 阻止编译器跨查询复用组件值，也保留预热批次的计算。
            asm volatile("" ::: "memory");
            sum += query();
            asm volatile("" : : "r"(sum) : "memory");
        }
        return std::bit_cast<std::int64_t>(sum);
    };
    for (int i = 0; i < 3; ++i) batch();
    for (int round = 0; round < 15; ++round) {
        const auto before = Clock::now();
        const auto checksum = batch();
        const auto elapsed = std::chrono::duration_cast<Nanoseconds>(Clock::now() - before);
        std::cout << engine << ',' << build.count() << ',' << hits << ',' << round
                  << ',' << elapsed.count() << ',' << iterations << ',' << checksum << '\n';
    }
}
