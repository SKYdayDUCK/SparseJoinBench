#include <entityx/Entity.h>
#include "../native.hpp"

int main() try {
    entityx::EventManager events;
    entityx::EntityManager entities(events);
    for (int id = 0; id < (1 << 20); ++id) {
        const auto entity = entities.create().id();
        if (entity.index() != static_cast<std::uint32_t>(id))
            throw std::runtime_error("EntityX 实体编号与输入 ID 不一致");
        entities.assign<Velocity>(entity, Velocity{id % 251 + 1});
        entities.assign<Position>(entity, Position{id % 241 + 1});
        entities.assign<Health>(entity, Health{id % 239 + 1});
    }
    auto view = entities.entities_with_components<Velocity, Position, Health>();
    for (int step = 0; step < 16; ++step) {
        const int phase = step % 4;
        const int stride = phase == 0 ? 1 : 32768;
        const auto before = Clock::now();
        for (int i = 0; i < 32; ++i) {
            const int id = 512 + stride * i;
            const auto entity = entities.create_id(id);
            if (phase < 2)
                ++entities.component<Velocity>(entity)->value;
            else if (phase == 2)
                entities.remove<Health>(entity);
            else
                entities.assign<Health>(entity, Health{id % 239 + 1});
        }
        const auto write_ns = std::chrono::duration_cast<Nanoseconds>(Clock::now() - before).count();

        struct Batch { int k; std::int64_t read_ns, checksum; };
        Batch batches[] = {{1, 0, 0}, {8, 0, 0}, {64, 0, 0}};
        for (auto &batch : batches) {
            const auto start = Clock::now();
            std::uint64_t sum = 0;
            for (int i = 0; i < batch.k; ++i) {
                asm volatile("" ::: "memory");
                view.each([&](entityx::Entity entity, const Velocity &x, const Position &y, const Health &z) {
                    sum += static_cast<std::int64_t>(x.value) * y.value + z.value + entity.id().index() + 1;
                });
                asm volatile("" : : "r"(sum) : "memory");
            }
            batch.read_ns = std::chrono::duration_cast<Nanoseconds>(Clock::now() - start).count();
            batch.checksum = std::bit_cast<std::int64_t>(sum);
        }
        std::size_t hits = 0;
        view.each([&](entityx::Entity, const Velocity &, const Position &, const Health &) { ++hits; });
        for (const auto &batch : batches)
            std::cout << "EntityX," << step << ',' << batch.k << ',' << write_ns
                      << ",0," << batch.read_ns << ',' << hits << ',' << batch.checksum << '\n';
    }
} catch (const std::exception &error) {
    std::cerr << error.what() << '\n';
    return 1;
}
