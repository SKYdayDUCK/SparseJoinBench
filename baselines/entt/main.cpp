#include <entt/entt.hpp>

#include <array>
#include <bit>
#include <chrono>
#include <cstdint>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <vector>

using Clock = std::chrono::steady_clock;
enum class Entity : std::uint64_t {};
struct Velocity { std::int32_t value; };
struct Position { std::int32_t value; };
struct Health { std::int32_t value; };
struct Entry { std::int32_t id, value; };
static_assert(sizeof(Entry) == 8);

int main(int argc, char **argv) try {
    if (argc != 2) throw std::runtime_error("usage: entt.exe <fixture.bin>");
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

    const auto start = Clock::now();
    entt::basic_registry<Entity> registry;
    for (std::int32_t id = 0; id < universe; ++id) {
        if (registry.create() != static_cast<Entity>(id))
            throw std::runtime_error("unexpected EnTT entity numbering");
    }
    for (const auto &[id, value] : columns[0])
        registry.emplace<Velocity>(static_cast<Entity>(id), Velocity{value});
    for (const auto &[id, value] : columns[1])
        registry.emplace<Position>(static_cast<Entity>(id), Position{value});
    for (const auto &[id, value] : columns[2])
        registry.emplace<Health>(static_cast<Entity>(id), Health{value});
    auto group = registry.group<Velocity, Position, Health>();
    const auto build = std::chrono::duration_cast<std::chrono::nanoseconds>(Clock::now() - start);

    const auto query = [&]() {
        // 每轮重新读取组件，并让预热和计时轮的校验和都在查询结束前可观察。
        asm volatile("" ::: "memory");
        std::uint64_t sum = 0;
        group.each([&](Entity entity, const Velocity &x, const Position &y, const Health &z) {
            sum += static_cast<std::int64_t>(x.value) * y.value + z.value
                 + static_cast<std::int64_t>(entity) + 1;
        });
        asm volatile("" : : "r"(sum) : "memory");
        return std::bit_cast<std::int64_t>(sum);
    };
    for (int i = 0; i < 3; ++i) query();
    for (int round = 0; round < 15; ++round) {
        const auto before = Clock::now();
        const auto checksum = query();
        const auto elapsed = std::chrono::duration_cast<std::chrono::nanoseconds>(Clock::now() - before);
        std::cout << "EnTT," << build.count() << ',' << group.size() << ',' << round
                  << ',' << elapsed.count() << ',' << checksum << '\n';
    }
} catch (const std::exception &error) {
    std::cerr << error.what() << '\n';
    return 1;
}
