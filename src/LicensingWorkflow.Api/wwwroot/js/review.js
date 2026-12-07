if (window.jQuery) {
    const $status = $("#application-status");
    const $message = $("#transition-message");

    $status.on("submit", "#transition-form", function (event) {
        event.preventDefault();
        const $form = $(this);
        const $button = $form.find("button[type=submit]");
        $button.prop("disabled", true);
        $message.text("");

        $.ajax({
            url: this.action,
            method: "POST",
            contentType: "application/json",
            dataType: "html",
            headers: {
                RequestVerificationToken: $form.find("input[name=__RequestVerificationToken]").val()
            },
            data: JSON.stringify({
                to: $form.find("[name=to]").val(),
                note: $form.find("[name=note]").val() || null
            })
        }).done(function (html) {
            $status.html(html);
            $status.find("button[type=submit]").prop("disabled", false);
            $status.find("#current-status").trigger("focus");
            $message.text("Status updated.");
        }).fail(function (response) {
            const errors = {
                400: "The request could not be validated. Reload the page and try again.",
                401: "Your session has expired. Sign in and try again.",
                403: "Your role cannot make that status change.",
                404: "This application is no longer available.",
                409: "That status change is no longer available. Reload the page and try again."
            };
            $message.text(errors[response.status] || "Could not update the status. Try again.");
            $button.prop("disabled", false);
        });
    });
    $status.find("button[type=submit]").prop("disabled", false);
    $message.empty();
}
