#include <cstdio>

struct Player {
    char name[8] = {};
    int  health  = 100;
};

void hit(Player& p, int damage) {
    p.health -= damage;
}

void heal(Player& p, int amount) {
    p.health += amount;
    if (p.health > 100) p.health = 100;
}

void setName(Player& p, const char* name) {
    for (int i = 0; name[i]; ++i)
        p.name[i] = name[i];
}

int main() {
    Player hero;
    setName(hero, "Ayla");

    hit(hero, 30);
    heal(hero, 10);
    setName(hero, "Sir Galahad");
    hit(hero, 20);

    printf("%s: %d HP\n", hero.name, hero.health);  // expect 60
}
