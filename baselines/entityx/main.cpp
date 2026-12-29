#include <entityx/Entity.h>
#include "../native.hpp"

int main(int argc, char **argv) try {
    const auto [universe, columns, iterations] = load(argc, argv);
    const auto start = Clock::now();
    entityx::EventManager events;
    entityx::EntityManager entities(events);
    for (std::int32_t id = 0; id < universe; ++id) {
        if (entities.create().id().index() != static_cast<std::uint32_t>(id))
            throw std::runtime_error("unexpected EntityX entity numbering");
    }
    for (const auto &[id, value] : columns[0])
        entities.assign<Velocity>(entities.create_id(id), Velocity{value});
    for (const auto &[id, value] : columns[1])
        entities.assign<Position>(entities.create_id(id), Position{value});
    for (const auto &[id, value] : columns[2])
        entities.assign<Health>(entities.create_id(id), Health{value});
    auto view = entities.entities_with_components<Velocity, Position, Health>();
    const auto build = std::chrono::duration_cast<Nanoseconds>(Clock::now() - start);

    std::size_t hits = 0;
    view.each([&](entityx::Entity, const Velocity &, const Position &, const Health &) {
        ++hits;
    });
    measure("EntityX", build, hits, iterations, [&]() {
        std::uint64_t sum = 0;
        view.each([&](entityx::Entity entity, const Velocity &x, const Position &y, const Health &z) {
            sum += static_cast<std::int64_t>(x.value) * y.value + z.value + entity.id().index() + 1;
        });
        return sum;
    });
} catch (const std::exception &error) {
    std::cerr << error.what() << '\n';
    return 1;
}
