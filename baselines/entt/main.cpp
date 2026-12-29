#include <entt/entt.hpp>
#include "../native.hpp"

enum class Entity : std::uint64_t {};

int main(int argc, char **argv) try {
    const auto [universe, columns, iterations] = load(argc, argv);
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
    const auto build = std::chrono::duration_cast<Nanoseconds>(Clock::now() - start);

    measure("EnTT", build, group.size(), iterations, [&]() {
        std::uint64_t sum = 0;
        group.each([&](Entity entity, const Velocity &x, const Position &y, const Health &z) {
            sum += static_cast<std::int64_t>(x.value) * y.value + z.value
                 + static_cast<std::int64_t>(entity) + 1;
        });
        return sum;
    });
} catch (const std::exception &error) {
    std::cerr << error.what() << '\n';
    return 1;
}
