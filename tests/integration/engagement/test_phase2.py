from dataclasses import replace
from types import SimpleNamespace

import pytest

from discordbot.engagement.adapters.discord_ui import EngagementCog
from test_discord import interaction, member


@pytest.mark.asyncio
async def test_music_text_never_touches_score_or_next_reward(service, clock):
    service.config = replace(service.config, music_channels=((100, 55),))
    cog = EngagementCog(service)
    item = SimpleNamespace(guild=SimpleNamespace(id=100), author=SimpleNamespace(id=10, bot=False),
                           channel=SimpleNamespace(id=56), created_at=clock.now(), id=1, content='synthetic')
    await cog.on_message(item)
    original = await service.profile(100, 10)
    assert original.text > 0
    item.channel.id = 55
    for content in ('synthetic', 'text https://youtu.be/one', 'https://youtu.be/one'):
        item.id += 1
        item.content = content
        await cog.on_message(item)
    assert await service.profile(100, 10) == original
    item.id += 1
    item.channel.id = 56
    item.content = 'synthetic'
    await cog.on_message(item)
    assert (await service.profile(100, 10)).text == original.text * 2


@pytest.mark.asyncio
@pytest.mark.parametrize('private', [False, True])
async def test_birthday_list_default_public_and_private(service, private):
    cog = EngagementCog(service)
    await cog.register_birthday.callback(cog, interaction(42), member(), 2, 29)
    request = interaction()
    await cog.list_birthdays.callback(cog, request, **({'ephemeral': True} if private else {}))
    assert request.response.send_message.await_args.kwargs['ephemeral'] is private
